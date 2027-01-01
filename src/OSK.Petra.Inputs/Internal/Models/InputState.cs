using OSK.Petra.Inputs.Abstractions.Runtime;
using System;
using System.Collections.Generic;
using OSK.Petra.Inputs.Abstractions.Devices;
using System.Linq;

namespace OSK.Petra.Inputs.Internal.Models;

internal abstract class InputState(IInput input) : IInputState
{
    #region Variables

    internal IInputEvent[] LastReceivedEvents { get; set; } = [];

    private readonly Dictionary<Type, ICapabilityDetails> _detailLookup = [];

    private bool _hasStatusBeenSet;
    private InputPhase? _processedPhase;

    private List<IInputState> _consumedStates = [];

    #endregion

    #region IInputState

    public event Action<IInputState>? Disposed;

    public bool IsDisposed { get; private set; }

    public IInput? InputConsumer { get; set; }

    public IInput Input => input;

    public bool IsNewActivation { get; private set; } = true;

    public InputPhase Phase { get; private set; }

    /// <summary>
    /// Whether actions should run for the current phase. Start and End only trigger once per press, while Active triggers every time the input is processed.
    /// </summary>
    internal bool IsPhaseTriggered => Phase is InputPhase.Active || Phase != _processedPhase;

    public TimeSpan Duration { get; internal set; }

    public TDetails? GetDetails<TDetails>() 
        where TDetails : ICapabilityDetails
        => _detailLookup.TryGetValue(typeof(TDetails), out var detail) && detail is TDetails typedDetail
            ? typedDetail
            : default;

    public void SetDetails<TDetails>(TDetails detail) 
        where TDetails : ICapabilityDetails
    {
        if (detail is null)
        {
            throw new ArgumentNullException(nameof(detail));
        }

        _detailLookup[typeof(TDetails)] = detail;
    }

    public bool TryConsume(IInputState state)
    {
        if (InputConsumer is not null)
        {
            return false;
        }
        if (state.InputConsumer is not null)
        {
            return state.InputConsumer == Input;
        }

        state.InputConsumer = Input;
        state.Disposed += DisposeWithConsumed;

        _consumedStates.Add(state);

        return true;
    }

    public void CombinePhase(InputPhase phase)
    {
        // Pressing an input again after it ended is a new press, so the time it is held starts over
        if (!_hasStatusBeenSet && Phase is InputPhase.End && phase is InputPhase.Start)
        {
            Duration = TimeSpan.Zero;
        }

        Phase = _hasStatusBeenSet
            ? Phase.Combine(phase)
            : phase;

        _hasStatusBeenSet = true;
    }

    public void Reset()
    {
        IsNewActivation = false;
        _processedPhase = Phase;
        _hasStatusBeenSet = false;
    }

    public void Dispose()
    {
        DisposeWithConsumed(null);
    }

    #endregion

    #region Helpers

    private void DisposeWithConsumed(IInputState? disposingState)
    {
        if (IsDisposed)
        {
            return;
        }

        foreach (var state in _consumedStates.Where(s => disposingState is null || s != disposingState))
        {
            state.Disposed -= DisposeWithConsumed;
            state.InputConsumer = null;
        }

        OnDispose();
        IsDisposed = true;
        Disposed?.Invoke(this);
    }

    public abstract InputOriginationSource GetOriginationSource();

    protected abstract void OnDispose();

    #endregion
}

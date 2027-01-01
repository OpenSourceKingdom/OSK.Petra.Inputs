using Microsoft.Extensions.Logging;
using OSK.Operations.Outputs;
using OSK.Operations.Outputs.Models;
using OSK.Petra.Inputs.Abstractions;
using OSK.Petra.Inputs.Abstractions.Configuration;
using OSK.Petra.Inputs.Abstractions.Runtime;
using OSK.Petra.Inputs.Capabilities.Pointer;
using OSK.Petra.Inputs.Capabilities.Power;
using OSK.Petra.Inputs.Internal.Models;
using OSK.Petra.Inputs.Notifications;
using OSK.Petra.Inputs.Options;
using OSK.Petra.Inputs.Ports;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OSK.Petra.Inputs.Abstractions.Devices;

namespace OSK.Petra.Inputs.Internal.Services;

internal partial class InputService : IInputService
{
    #region Variables

    private bool _inputPaused;

    private readonly IEnumerable<IInputCapability> _capabilities;
    private readonly IInputSystemConfigurationProvider _configurationProvider;
    private readonly ISchemeService _schemeService;
    private readonly IUserManager _userManager;
    private readonly IDeviceCatalogProvider _deviceCatalogProvider;
    private readonly IInputSystemNotifier _systemNotifier;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<InputService> _logger;

    private bool _globalActionSupression;
    private readonly Dictionary<int, UserInputContext> _userContexts = [];

    private DeviceCatalog? _topologyCatalog;

    #endregion

    #region Constructors

    public InputService(IEnumerable<IInputCapability> capabilities, IInputSystemConfigurationProvider configurationProvider, IUserManager userManager, ISchemeService schemeService, 
        IDeviceCatalogProvider deviceCatalogProvider, IInputSystemNotifier systemNotifier, IServiceProvider serviceProvider, ILogger<InputService> logger)
    {
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        _configurationProvider = configurationProvider ?? throw new ArgumentNullException(nameof(configurationProvider));
        _schemeService = schemeService ?? throw new ArgumentNullException(nameof(schemeService));
        _deviceCatalogProvider = deviceCatalogProvider ?? throw new ArgumentNullException(nameof(deviceCatalogProvider));
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _systemNotifier = systemNotifier ?? throw new ArgumentNullException(nameof(systemNotifier));
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        if (systemNotifier is null)
        {
            throw new ArgumentNullException(nameof(systemNotifier));
        }

        systemNotifier.OnDeviceNotification += ProcessDeviceNotification;
        systemNotifier.OnUserNotification += ProcessUserNotification;
        systemNotifier.OnSystemNotification += ProcessSystemNotification;
    }

    #endregion

    #region IInputService

    public bool PauseInput 
    {
        get => _inputPaused;
        set
        {
            if (_inputPaused == value)
            {
                return;
            }

            _inputPaused = value;
            _systemNotifier.Notify(new InputMonitorStatusChangedNotification(isMonitoringInput: !_inputPaused));
            LogInputMonitoringStatusChanged(_logger, !_inputPaused);

            // Clear out input states if state monitoring has changed
            foreach (var context in _userContexts.Values)
            {
                context.Scheme = null;
            }
        }
    }

    public bool AreUserActionsSurpressed(int userId, int actionGroupId)
        => _globalActionSupression
            ? true
            : _userContexts.TryGetValue(userId, out var userContext) && userContext.IsSuppressed(actionGroupId);

    public void Update(TimeSpan delta)
    {
        foreach (var userContext in _userContexts.Values.ToArray())
        {
            var scheme = userContext.Scheme;
            foreach (var inputState in userContext.GetInputStateSnapshot().ToArray())
            {
                // An action can change the scheme, or pause the input, and the remaining inputs no longer apply after that
                if (!ReferenceEquals(userContext.Scheme, scheme))
                {
                    break;
                }
                if (inputState.IsDisposed)
                {
                    continue;
                }

                inputState.Duration = inputState.Duration.Add(delta);
                ProcessInput(userContext, inputState, delta);
            }
        }
    }

    public void UpdateInputCapture(TimeSpan delta)
    {
        foreach (var userContext in _userContexts.Values.ToArray())
        {
            if (userContext.EditorInputCaptureTimeout?.Delay is not TimeSpan remainingTime)
            {
                continue;
            }

            remainingTime -= delta;
            if (remainingTime > TimeSpan.Zero)
            {
                userContext.EditorInputCaptureTimeout = new SchemeEditorDelay() { Delay = remainingTime };
                continue;
            }

            userContext.EditorInputCaptureTimeout = null;
            _systemNotifier.Notify(new SchemeEditorInputCaptureTimeoutNotification(userContext.UserId));
        }
    }

    public async Task<Output> InitializeAsync(CancellationToken cancellationToken = default)
    {
        var getCatalogOutput = await _deviceCatalogProvider.GetCatalogAsync(cancellationToken);
        if (!getCatalogOutput.IsSuccessful)
        {
            return getCatalogOutput;
        }

        _topologyCatalog = getCatalogOutput.Data;
        foreach (var userContext in _userContexts.Values)
        {
            userContext.Scheme = null;
        }

        return Out.Success();
    }

    #endregion

    #region Helpers

    private IDeviceDescriptor? GetDeviceOrGeneric(DeviceIdentity deviceIdentity)
    {
        Debug.Assert(_topologyCatalog is not null);
        var topologyPage = _topologyCatalog.GetPage(deviceIdentity);
        if (topologyPage is null)
        {
            return null;
        }

        // Attempt exact device match first
        var matchedDevice = topologyPage.Devices.FirstOrDefault(device => device.Identity == deviceIdentity);
        if (matchedDevice is not null)
        {
            return matchedDevice;
        }

        // Attempt family match
        matchedDevice = topologyPage.Devices.FirstOrDefault(device => device.Identity.DeviceFamily == deviceIdentity.DeviceFamily && device.IsGenericDevice());
        if (matchedDevice is not null)
        {
            return matchedDevice;
        }

        // Generic topology match
        return topologyPage.Devices.FirstOrDefault(device => device.IsGenericDevice());
    }

    internal bool IsGlobalInputSuppressed => _globalActionSupression;

    internal IEnumerable<UserInputContext> UserContexts => _userContexts.Values;

    /// <summary>
    /// An internal method to make testing easier to access and trigger
    /// </summary>
    /// <param name="notification">The notification to send for processing</param>
    internal void ProcessNotificationForTest(IInputSystemNotification notification)
    {
        switch (notification)
        {
            case DeviceInputNotification inputNotification:
                ProcessDeviceNotification(inputNotification);
                break;
            case UserNotification userNotification:
                ProcessUserNotification(userNotification);
                break;
            case SystemNotification systemNotification:
                ProcessSystemNotification(systemNotification);
                break;
        }
    }

    private void ProcessSystemNotification(SystemNotification systemNotification)
    {
        switch (systemNotification)
        {
            case ModifyActionGroupSuppressionNotification modifyActionGroupSuppressionNotification:
                var hasActionFilter = modifyActionGroupSuppressionNotification.ActionGroups is not null && modifyActionGroupSuppressionNotification.ActionGroups.Length > 0;
                var hasUserFilter = modifyActionGroupSuppressionNotification.UserIds is not null && modifyActionGroupSuppressionNotification.UserIds.Length > 0;

                // Global
                if (!hasActionFilter && !hasUserFilter)
                {
                    _globalActionSupression = modifyActionGroupSuppressionNotification.Suppress;
                    foreach (var userContext in _userContexts.Values)
                    {
                        userContext.Suppress(actionGroups: null, isSuppressed: _globalActionSupression);
                    }

                    return;
                }

                var userContexts = hasUserFilter
                    ? modifyActionGroupSuppressionNotification.UserIds.Where(id => _userContexts.TryGetValue(id, out _)).Select(id => _userContexts[id])
                    : _userContexts.Values;

                foreach (var useContext in userContexts)
                {
                    useContext.Suppress(actionGroups: modifyActionGroupSuppressionNotification.ActionGroups, modifyActionGroupSuppressionNotification.Suppress);
                }

                break;
            case SchemeEditorInputCaptureInitiatedNotification inputCaptureInitiatedNotification:
                if (_userContexts.TryGetValue(inputCaptureInitiatedNotification.UserId, out var initiatedUserContext))
                {
                    initiatedUserContext.EditorInputCaptureTimeout = new SchemeEditorDelay()
                    {
                        Delay = inputCaptureInitiatedNotification.CaptureTimeout
                    };
                }
                break;
            case SchemeEditorInputCaptureTimeoutNotification inputCaptureTimeoutNotification:
                if (_userContexts.TryGetValue(inputCaptureTimeoutNotification.UserId, out var timeoutUserContext))
                {
                    timeoutUserContext.EditorInputCaptureTimeout = null;
                }
                break;
            case InputSystemFocusNotification focusNotification:
                PauseInput = !focusNotification.HasFocus;
                break;
        }
    }

    private void ProcessUserNotification(UserNotification userNotification)
    {
        switch (userNotification)
        {
            case UserRemovedNotification userRemovedNotification:
                _userContexts.Remove(userRemovedNotification.User.Id);
                break;
            case UserJoinedNotification userJoinedNotification:
                AddInputContext(userJoinedNotification.User);
                break;
            case UserActiveDefinitionChangeNotification definitionChangeNotification:
                ActivateDefinitionScheme(definitionChangeNotification.User);
                break;
            case UserActiveSchemeChangeNotification schemeChangeNotification:
                if (_userContexts.TryGetValue(schemeChangeNotification.User.Id, out var schemeUserContext))
                {
                    SetScheme(schemeUserContext, _schemeService.GetActiveSchemeForUser(schemeUserContext.UserId));
                }
                break;
        }
    }

    private void ProcessDeviceNotification(DeviceNotification deviceNotification)
    {
        if (_topologyCatalog is null)
        {
            LogInputSystemNotInitializedWarning(_logger);
            return;
        }

        if (deviceNotification is not DeviceInputNotification inputNotification)
        {
            return;
        }

        var configuration = _configurationProvider.Configuration;
        if (!configuration.IsTopologySupported(inputNotification.DeviceIdentifier.DeviceIdentity.TopologyName))
        {
            LogUnsupportedInputDeviceInformation(_logger, inputNotification.DeviceIdentifier);
            _systemNotifier.Notify(new UnrecognizedDeviceNotification(inputNotification.DeviceIdentifier));
            return;
        }

        var user = TryGetOrPairUserForDevice(configuration, inputNotification.DeviceIdentifier);
        if (user is null)
        {
            LogNoInputUserForDeviceWarning(_logger, deviceNotification.DeviceIdentifier);
            _systemNotifier.Notify(new UnpairedDeviceInputNotification(inputNotification.DeviceIdentifier, inputNotification.InputId));
            return;
        }

        var setSchemeOutput = _schemeService.SetActiveSchemeForDevice(user.Id, inputNotification.DeviceIdentifier.DeviceIdentity);
        if (!setSchemeOutput.IsSuccessful)
        {
            return;
        }

        if (!_userContexts.TryGetValue(user.Id, out var userContext))
        {
            userContext = AddInputContext(user, setSchemeOutput.Data);
        }

        SetScheme(userContext, setSchemeOutput.Data);

        var deviceContext = userContext.GetOrAddDevice(deviceNotification.DeviceIdentifier, 
            identifier => GetDeviceOrGeneric(identifier.DeviceIdentity) ?? throw new InvalidOperationException($"Unexpected issue getting a specific or generic device for {identifier.DeviceIdentity}"));
        var input = deviceContext.DeviceDescriptor.GetInput(inputNotification.InputId);
        if (input is null)
        {
            LogUnsupportedInputInformation(_logger, inputNotification.DeviceIdentifier, "");
            _systemNotifier.Notify(new UnrecognizedDeviceInputNotification(inputNotification.DeviceIdentifier, input?.Id));
            return;
        }

        if (userContext.EditorInputCaptureTimeout is not null)
        {
            if (IsCapturable(input, inputNotification.InputEvents))
            {
                userContext.EditorInputCaptureTimeout = null;
                _systemNotifier.Notify(new SchemeEditorInputCapturedNotification(userContext.UserId, inputNotification.DeviceIdentifier.DeviceIdentity, input));
            }

            return;
        }
        if (PauseInput)
        {
            return;
        }

        var inputState = deviceContext.GetOrCreateState(input);
        inputState.LastReceivedEvents = inputNotification.InputEvents;

        ProcessInput(userContext, inputState, inputNotification.DeltaTime);
    }

    private void ProcessInput(UserInputContext userContext, InputState inputState, TimeSpan deltaTime)
    {
        foreach (var inputEvent in inputState.LastReceivedEvents)
        {
            foreach (var capability in _capabilities.Where(capability => capability.CanProcess(inputEvent)))
            {
                capability.Process(userContext, inputState, inputEvent, deltaTime);
                if (inputState.IsDisposed)
                {
                    return;
                }
            }
        }

        if (!inputState.IsConsumed())
        {
            // The action can change the scheme of the user
            var scheme = userContext.Scheme;
            var originationSource = inputState.GetOriginationSource();
            var action = originationSource switch
            {
                DeviceOriginationSource deviceOrigination => scheme?.GetDeviceInputMap(deviceOrigination.DeviceIdentifier.DeviceIdentity, deviceOrigination.Input.Id)?.Action,
                VirtualOriginationSource virtualOrigination => scheme?.GetVirtualInputMap(virtualOrigination.VirtualInput)?.Action,
                _ => null
            };
            if (action is not null && inputState.IsPhaseTriggered && !userContext.IsSuppressed(action.ActionGroup) && action.TriggerPhases.Contains(inputState.Phase))
            {
                action.ActionExecutor(new InputEventContext(userContext.UserId, userContext, originationSource, inputState, deltaTime, _serviceProvider));
                LogInputActionTriggeredDebug(_logger, userContext.UserId, originationSource is DeviceOriginationSource deviceSource ? deviceSource.DeviceIdentifier.ToString() : "Virtual Input", scheme?.Name ?? "{Unknown}", action.Name);
                _systemNotifier.Notify(new ActionExecutedNotification(userContext.UserId, scheme!.DefinitionName, action.Name));
            }
        }

        inputState.Reset();
    }

    private IInputUser? TryGetOrPairUserForDevice(InputSystemConfiguration configuration, RuntimeDeviceIdentifier deviceIdentifier)
    {
        var user = _userManager.GetUserForDevice(deviceIdentifier.DeviceId);
        if (user is not null)
        {
            return user;
        }
        if (configuration.JoinPolicy.DevicePairingBehavior is DevicePairingBehavior.Manual)
        {
            LogUnpairdDeviceDueToPolicyInformation(_logger, deviceIdentifier);
            return null;
        }

        var inputConfiguration = _configurationProvider.Configuration.GetBestFitInputConfiguration(deviceIdentifier.DeviceIdentity);
        if (inputConfiguration is null)
        {
            LogUnpairedDeviceDueToUnsupportedConfigurationInformation(_logger, deviceIdentifier);
            return null;
        }

        var supportedConfigurations = configuration.InputConfigurations;
        var userDevicePairingData = _userManager.GetUsers().Select(user =>
        {
            var pairedDeviceSet = user.PairedDevices.Select(pairedDevice => pairedDevice.DeviceIdentifier.DeviceIdentity.TopologyName).ToHashSet();
            var completedConfigurations = supportedConfigurations.Count(configuration => configuration.TopologyNames.All(identity => pairedDeviceSet.Contains(identity)));
            var missingNewDevice = !pairedDeviceSet.Contains(deviceIdentifier.DeviceIdentity.TopologyName);
            var fewestDevicesToCompleteClosestCombinationWithDevice = missingNewDevice
                ? supportedConfigurations
                    .Where(configuration => configuration.TopologyNames.Contains(deviceIdentifier.DeviceIdentity.TopologyName))
                    .Select(configuration => configuration.TopologyNames.Count(identity => !pairedDeviceSet.Contains(identity)))
                    .Min()
                : 100;

            return new DevicePairingDetails(user, missingNewDevice, user.PairedDevices.Count, completedConfigurations, fewestDevicesToCompleteClosestCombinationWithDevice);
        }).ToArray();

        if (configuration.JoinPolicy.UserJoinBehavior is not UserJoinBehavior.Manual && configuration.JoinPolicy.MaxUsers > userDevicePairingData.Length
            && userDevicePairingData.All(pairingData => pairingData.TotalCompletedConfigurations >= 1))
        {
            LogNewUserCreatedDebug(_logger, deviceIdentifier);
            var createUserOutput = _userManager.CreateUser(new UserJoinOptions() { DevicesToPair = [deviceIdentifier] });
            return createUserOutput.IsSuccessful
                ? createUserOutput.Data
                : null;
        }

        switch (configuration.JoinPolicy.DevicePairingBehavior)
        {
            case DevicePairingBehavior.Balanced:
                var pairingUser = userDevicePairingData.OrderByDescending(pairingData => pairingData.MissingDevice)
                                                  .ThenBy(pairingData => pairingData.MinimumDevicesToCompleteCombination)
                                                  .ThenBy(pairingData => pairingData.TotalPairedDevices)
                                                  .ThenBy(pairingData => pairingData.TotalCompletedConfigurations)
                                                  .FirstOrDefault().User;
                var pairedDeviceOutput = _userManager.PairDevice(pairingUser.Id, deviceIdentifier);
                if (pairedDeviceOutput.IsSuccessful)
                {
                    return pairingUser;
                }

                LogDevicePairingFailedWarning(_logger, pairingUser.Id, deviceIdentifier);
                _systemNotifier.Notify(new DevicePairingFailedNotification(pairingUser.Id, deviceIdentifier));
                return pairingUser;
            default:
                return null;
        }
    }

    private void ActivateDefinitionScheme(IInputUser user)
    {
        var activeScheme = _schemeService.GetActiveSchemeForUser(user.Id);
        if (activeScheme is null || !_userContexts.TryGetValue(user.Id, out var userContext))
        {
            return;
        }

        // Continue with the devices the user was already using, if the new definition supports them
        var setSchemeOutput = _schemeService.SetActiveSchemeForDevice(user.Id, activeScheme.GetDeviceIdentities().First());
        SetScheme(userContext, setSchemeOutput.IsSuccessful ? setSchemeOutput.Data : null);
    }

    private static void SetScheme(UserInputContext userContext, InputScheme? scheme)
    {
        // Setting a scheme clears the state of all inputs, so it should only be set if it changed
        if (!ReferenceEquals(userContext.Scheme, scheme))
        {
            userContext.Scheme = scheme;
        }
    }

    /// <summary>
    /// Only a press can be captured, so that moving the mouse or releasing the button that started the capture is ignored
    /// </summary>
    private static bool IsCapturable(IDeviceInput input, IInputEvent[] inputEvents)
    {
        var settings = input is IInput<PowerSettings> powerInput
            ? powerInput.Settings
            : new PowerSettings();
        return inputEvents.Any(inputEvent => inputEvent switch
        {
            PowerEvent powerEvent => powerEvent.IsActivated(settings),
            PointerEvent => false,
            _ => true
        });
    }

    private UserInputContext AddInputContext(IInputUser user, InputScheme? scheme = null)
    {
        var userContext = new UserInputContext(user.Id)
        {
            Scheme = scheme
        };
        _userContexts[user.Id] = userContext;

        if (_globalActionSupression)
        {
            userContext.Suppress(null, true);
        }

        return userContext;
    }

    #endregion
}

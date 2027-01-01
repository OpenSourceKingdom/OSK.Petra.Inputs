using Microsoft.Extensions.Logging;
using Moq;
using OSK.Petra.Inputs.Abstractions.Devices;
using OSK.Petra.Inputs.Abstractions.Runtime;
using OSK.Petra.Inputs.Capabilities.Pointer;
using OSK.Petra.Inputs.Capabilities.Power;
using OSK.Petra.Inputs.Internal.Models;
using OSK.Petra.Inputs.UnitTests._Helpers;

namespace OSK.Petra.Inputs.UnitTests.Capabilities.Power;

public class PowerCapabilityTests
{
    #region Variables

    private readonly Mock<IPowerInput> _mockInput;
    private readonly Mock<IUserInputContext> _mockContext;
    private readonly Mock<IInputState> _mockState;
    private readonly PowerCapability _capability;

    #endregion

    #region Constructors

    public PowerCapabilityTests()
    {
        _mockInput = new Mock<IPowerInput>();
        _mockInput.SetupGet(m => m.Settings).Returns(new PowerSettings());

        _mockContext = new Mock<IUserInputContext>();
        _mockState = new Mock<IInputState>();
        _mockState.SetupGet(m => m.Phase).Returns(InputPhase.Start);
        _mockState.SetupGet(m => m.Duration).Returns(TimeSpan.FromSeconds(1));
        _mockState.SetupGet(m => m.IsNewActivation).Returns(false);

        _capability = new PowerCapability(TestConfigurationHelper.CreateOptions<PowerCapabilityOptions>(), Mock.Of<ILogger<PowerCapability>>());
    }

    #endregion

    #region CanProcess

    [Fact]
    public void CanProcess_InputIsPower_ReturnsTrue()
    {
        // Arrange/Act
        var result = _capability.CanProcess(new PowerEvent());

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void CanProcess_InputIsNotPower_ReturnsFalse()
    {
        // Arrange/Act
        var result = _capability.CanProcess(new PointerEvent());

        // Assert
        Assert.False(result);
    }

    #endregion

    #region Process

    [Fact]
    public void Process_NullContext_DoesNotProcess()
    {
        // Arrange
        _mockState.SetupGet(m => m.Input)
            .Returns(_mockInput.Object);

        // Act
        _capability.Process(null!, _mockState.Object, new PowerEvent(), TimeSpan.Zero);

        // Assert
        _mockState.Verify(m => m.Input, Times.Never);
    }

    [Fact]
    public void Process_NullState_DoesNotProcess()
    {
        // Act
        _capability.Process(_mockContext.Object, null!, new PowerEvent(), TimeSpan.Zero);

        // Assert

        // Power capability calls a function on the state directly if ran, so no exception validates success
    }

    [Fact]
    public void Process_InputEventIsNotPowerEvent_DoesNotProcess()
    {
        // Arrange
        var mockNonPower = new Mock<IDeviceInput>();
        _mockState.SetupGet(m => m.Input).Returns(mockNonPower.Object);

        // Act
        _capability.Process(_mockContext.Object, _mockState.Object, new PointerEvent(), TimeSpan.Zero);

        // Assert
        _mockState.Verify(m => m.Input, Times.Never);
    }

    [Fact]
    public void Process_EndPhase_AllowReactivation_DisposesWhenTimeExceeded()
    {
        // Arrange
        _mockInput.SetupGet(m => m.Settings).Returns(new PowerSettings { AllowReactivation = true });

        var options = new PowerCapabilityOptions { ReactivationTime = TimeSpan.FromSeconds(1) };
        var capability = new PowerCapability(TestConfigurationHelper.CreateOptions(options), Mock.Of<ILogger<PowerCapability>>());

        var existingDetails = new PowerDetails()
        {
            Axis = PowerAxis.X,
            Power = 0.5,
            TimeSinceLastActivation = TimeSpan.FromSeconds(1),
            ActivationCount = 0
        };
        _mockState.SetupGet(m => m.Phase).Returns(InputPhase.End);
        _mockState.SetupGet(m => m.Input).Returns(_mockInput.Object);
        _mockState.Setup(m => m.GetDetails<PowerDetails>())
            .Returns(existingDetails);

        // Act
        capability.Process(_mockContext.Object, _mockState.Object, PowerEvent.Zero(), TimeSpan.FromSeconds(2));

        // Assert
        _mockState.Verify(m => m.Dispose(), Times.Once);
    }

    [Fact]
    public void Process_EndPhase_NoReactivation_Disposes()
    {
        // Arrange
        _mockInput.SetupGet(m => m.Settings).Returns(new PowerSettings { AllowReactivation = false });

        var capability = new PowerCapability(TestConfigurationHelper.CreateOptions<PowerCapabilityOptions>(), Mock.Of<ILogger<PowerCapability>>());

        var existingDetails = new PowerDetails()
        {
            Axis = PowerAxis.X,
            Power = 0.5,
            TimeSinceLastActivation = TimeSpan.Zero,
            ActivationCount = 0
        };
        _mockState.SetupGet(m => m.Phase).Returns(InputPhase.End);
        _mockState.SetupGet(m => m.Input).Returns(_mockInput.Object);
        _mockState.Setup(m => m.GetDetails<PowerDetails>())
            .Returns(existingDetails);

        _mockState.SetupGet(m => m.Phase).Returns(InputPhase.End);
        _mockState.SetupGet(m => m.Input).Returns(_mockInput.Object);

        // Act
        capability.Process(_mockContext.Object, _mockState.Object, PowerEvent.Zero(PowerAxis.One), TimeSpan.FromSeconds(1));

        // Assert
        _mockState.Verify(m => m.Dispose(), Times.Once);
    }

    [Fact]
    public void Process_PowerAboveThreshold_StartPhase_WhenBelowActiveThreshold()
    {
        // Arrange
        var options = new PowerCapabilityOptions { ActiveTimeThreshold = TimeSpan.FromSeconds(10) };
        var capability = new PowerCapability(TestConfigurationHelper.CreateOptions(options), Mock.Of<ILogger<PowerCapability>>());

        _mockInput.SetupGet(m => m.Settings).Returns(new PowerSettings());
        _mockState.SetupGet(m => m.Phase).Returns(InputPhase.Start);
        _mockState.SetupGet(m => m.Input).Returns(_mockInput.Object);
        _mockState.SetupGet(m => m.Duration).Returns(TimeSpan.FromSeconds(1));

        // Act
        capability.Process(_mockContext.Object, _mockState.Object, new PowerEvent(PowerAxis.One, 1), TimeSpan.FromSeconds(1));

        // Assert - should not throw
    }

    [Fact]
    public void Process_PowerAboveThreshold_ActivePhase_WhenAboveActiveThreshold()
    {
        // Arrange
        var options = new PowerCapabilityOptions { ActiveTimeThreshold = TimeSpan.FromSeconds(0.5) };
        var capability = new PowerCapability(TestConfigurationHelper.CreateOptions(options), Mock.Of<ILogger<PowerCapability>>());

        _mockInput.SetupGet(m => m.Settings).Returns(new PowerSettings());
        _mockState.SetupGet(m => m.Phase).Returns(InputPhase.Start);
        _mockState.SetupGet(m => m.Input).Returns(_mockInput.Object);
        _mockState.SetupGet(m => m.Duration).Returns(TimeSpan.FromSeconds(1));

        // Act
        capability.Process(_mockContext.Object, _mockState.Object, new PowerEvent(PowerAxis.One, 1), TimeSpan.FromSeconds(1));

        // Assert - should not throw
    }

    [Fact]
    public void Process_PowerBelowThreshold_SetsPhaseToEnd()
    {
        // Arrange
        var options = new PowerCapabilityOptions();
        var capability = new PowerCapability(TestConfigurationHelper.CreateOptions(options), Mock.Of<ILogger<PowerCapability>>());

        _mockInput.SetupGet(m => m.Settings).Returns(new PowerSettings());
        _mockState.SetupGet(m => m.Phase).Returns(InputPhase.Start);
        _mockState.SetupGet(m => m.Input).Returns(_mockInput.Object);

        _mockInput.Setup(m => m.Settings)
            .Returns(new PowerSettings()
            {
                PowerSensitivityThreshold = 0.5f
            });

        // Act
        capability.Process(_mockContext.Object, _mockState.Object, new PowerEvent(PowerAxis.One, .1f), TimeSpan.FromSeconds(1));

        // Assert
        _mockState.Verify(m => m.CombinePhase(It.Is<InputPhase>(p => p == InputPhase.End)), Times.Once);
    }

    [Fact]
    public void Process_CombinationInput_AllBaseInputsActive_TriggersCombination()
    {
        // Arrange
        var options = new PowerCapabilityOptions();
        var capability = new PowerCapability(TestConfigurationHelper.CreateOptions(options), Mock.Of<ILogger<PowerCapability>>());

        var combinationInput = new PowerCombinationInput([new(DeviceIdentities.GenericKeyboard, 1), new(DeviceIdentities.GenericKeyboard, 2)]);

        var mockDeviceInput = new Mock<IDeviceInput>();
        mockDeviceInput.SetupGet(m => m.Id)
            .Returns(1);
        IInputState? previousState1 = new DeviceInputState(new(new(1, DeviceIdentities.GenericKeyboard), Mock.Of<IDeviceDescriptor>()), mockDeviceInput.Object);

        _mockContext
            .SetupSequence(m => m.TryGetInputState(
                It.IsAny<DeviceIdentity>(),
                1,
                out previousState1))
            .Returns(true);

        var mockVirtualContext = new Mock<IVirtualInputContext>();
        mockVirtualContext.Setup(m => m.GetInputs<IPowerCombinationInput>())
            .Returns([combinationInput]);
        mockVirtualContext.Setup(m => m.GetOrCreateState(It.IsAny<IVirtualInput>(), It.IsAny<Func<IInputEvent[]>>()))
            .Returns(Mock.Of<IInputState>());

        _mockContext.Setup(m => m.VirtualInputContext)
            .Returns(mockVirtualContext.Object);


        var mockDeviceInput2 = new Mock<IDeviceInput>();
        mockDeviceInput2.SetupGet(m => m.Id)
            .Returns(2);
        IInputState? previousState2 = new DeviceInputState(new(new(2, DeviceIdentities.GenericKeyboard), Mock.Of<IDeviceDescriptor>()), mockDeviceInput.Object);

        _mockContext
            .SetupSequence(m => m.TryGetInputState(
                It.IsAny<DeviceIdentity>(),
                2,
                out previousState2))
            .Returns(true);

        var newState = new DeviceInputState(new(new(2, DeviceIdentities.GenericKeyboard), Mock.Of<IDeviceDescriptor>()), mockDeviceInput2.Object);

        // Act
        capability.Process(_mockContext.Object, newState, new PowerEvent(PowerAxis.One, .1f), TimeSpan.FromSeconds(1));

        // Assert
        mockVirtualContext.Verify(m => m.GetOrCreateState(It.IsAny<IVirtualInput>(), It.IsAny<Func<IInputEvent[]>>()), Times.Once);
    }

    [Theory]
    [InlineData(InputPhase.Start, 1)]
    [InlineData(InputPhase.Active, 6)]
    [InlineData(InputPhase.End, 1)]
    public void Process_InputHeldPastThresholdAndReleased_TriggersPhaseExpectedTimes(InputPhase phase, int expectedCount)
    {
        // Arrange
        var system = new TestInputSystem(phase);

        // Act - the default threshold of 0.1 seconds is reached on the 5th of 10 updates of 20 ms
        system.Press(TestInputSystem.JumpId);
        system.Update(frames: 10);
        system.Release(TestInputSystem.JumpId);
        system.Update(frames: 3);

        // Assert
        Assert.Equal(expectedCount, system.Actions.Count);
    }

    [Theory]
    [InlineData(InputPhase.Start, 1)]
    [InlineData(InputPhase.Active, 0)]
    [InlineData(InputPhase.End, 1)]
    public void Process_InputReleasedBeforeThreshold_SkipsActivePhase(InputPhase phase, int expectedCount)
    {
        // Arrange
        var system = new TestInputSystem(phase);

        // Act
        system.Press(TestInputSystem.JumpId);
        system.Update(frames: 2);
        system.Release(TestInputSystem.JumpId);
        system.Update(frames: 3);

        // Assert
        Assert.Equal(expectedCount, system.Actions.Count);
    }

    [Theory]
    [InlineData(InputPhase.Start, 1)]
    [InlineData(InputPhase.Active, 6)]
    [InlineData(InputPhase.End, 1)]
    public void Process_CombinationHeldPastThresholdAndReleased_TriggersPhaseExpectedTimes(InputPhase phase, int expectedCount)
    {
        // Arrange
        var system = new TestInputSystem(phase);

        // Act - a combination starts on the first update after all of its inputs are pressed
        system.Press(TestInputSystem.FirstCombinationId);
        system.Press(TestInputSystem.SecondCombinationId);
        system.Update(frames: 10);
        system.Release(TestInputSystem.SecondCombinationId);
        system.Update(frames: 3);

        // Assert
        Assert.Equal(expectedCount, system.Actions.Count);
        Assert.All(system.Actions, action => Assert.Equal("Save", action));
    }

    [Fact]
    public void Process_CombinationInputPressedAgain_StartsCombinationAgain()
    {
        // Arrange
        var system = new TestInputSystem();
        system.Press(TestInputSystem.FirstCombinationId);

        // Act
        for (var i = 0; i < 2; i++)
        {
            system.Press(TestInputSystem.SecondCombinationId);
            system.Update(frames: 2);
            system.Release(TestInputSystem.SecondCombinationId);
            system.Update(frames: 3);
        }

        // Assert
        Assert.Equal(["Save", "Save"], system.Actions);
    }

    [Fact]
    public void Process_CombinationOnNamedGamepad_TriggersGenericCombination()
    {
        // Arrange
        var system = new TestInputSystem();
        var gamepad = DeviceIdentities.Gamepad(DeviceFamily.Xbox, "Xbox Controller");

        // Act
        system.Send(gamepad, TestInputSystem.FirstCombinationId, PowerEvent.Full());
        system.Send(gamepad, TestInputSystem.SecondCombinationId, PowerEvent.Full());
        system.Update();

        // Assert
        Assert.Equal(["Save"], system.Actions);
    }

    [Fact]
    public void Process_PressedAgainWithinReactivationTime_CountsPresses()
    {
        // Arrange
        var system = new TestInputSystem(reactivationTime: TimeSpan.FromMilliseconds(100));

        // Act
        system.Press(TestInputSystem.JumpId);
        system.Update(frames: 2);
        system.Release(TestInputSystem.JumpId);
        system.Update(frames: 2);
        system.Press(TestInputSystem.JumpId);

        // Assert
        Assert.Equal([1, 2], system.ActivationCounts);
    }

    [Fact]
    public void Process_PressedAgainAfterReactivationTime_RestartsCount()
    {
        // Arrange
        var system = new TestInputSystem(reactivationTime: TimeSpan.FromMilliseconds(100));

        // Act
        system.Press(TestInputSystem.JumpId);
        system.Release(TestInputSystem.JumpId);
        system.Update(frames: 10);
        system.Press(TestInputSystem.JumpId);

        // Assert
        Assert.Equal([1, 1], system.ActivationCounts);
    }

    [Fact]
    public void Process_PressedAgainBeforeUpdate_TriggersBothPresses()
    {
        // Arrange
        var system = new TestInputSystem();

        // Act
        system.Press(TestInputSystem.JumpId);
        system.Release(TestInputSystem.JumpId);
        system.Press(TestInputSystem.JumpId);

        // Assert
        Assert.Equal(["Jump", "Jump"], system.Actions);
    }

    [Theory]
    [InlineData(0.8f)]
    [InlineData(-0.8f)]
    public void Process_StickMoved_ReportsPowerWithDirection(float power)
    {
        // Arrange
        var system = new TestInputSystem();

        // Act
        system.Send(DeviceIdentities.GenericGamepad, TestInputSystem.MoveId, PowerEvent.Activate(PowerAxis.X, power));

        // Assert
        Assert.Equal(power, Assert.Single(system.Powers), 0.001);
    }

    #endregion
}

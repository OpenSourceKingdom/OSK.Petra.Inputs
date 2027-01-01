using Microsoft.Extensions.Logging;
using Moq;
using OSK.Operations.Outputs;
using OSK.Petra.Inputs.Abstractions;
using OSK.Petra.Inputs.Abstractions.Configuration;
using OSK.Petra.Inputs.Abstractions.Devices;
using OSK.Petra.Inputs.Abstractions.Runtime;
using OSK.Petra.Inputs.Capabilities.Power;
using OSK.Petra.Inputs.Internal;
using OSK.Petra.Inputs.Internal.Services;
using OSK.Petra.Inputs.Notifications;
using OSK.Petra.Inputs.Ports;

namespace OSK.Petra.Inputs.UnitTests._Helpers;

/// <summary>
/// Connects the real input services to each other, with an OnFoot definition for a keyboard and a gamepad, and a Vehicle definition for a keyboard
/// </summary>
internal class TestInputSystem
{
    #region Static

    public const int JumpId = 1;
    public const int MoveId = 2;
    public const int FirstCombinationId = 3;
    public const int SecondCombinationId = 4;

    public static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    #endregion

    #region Variables

    public List<string> Actions { get; } = [];
    public List<double> Powers { get; } = [];
    public List<int> ActivationCounts { get; } = [];
    public Mock<ISchemeRepository> Repository { get; } = new();

    public InputSystemNotifier Notifier { get; } = new();
    public InputSystemConfigurationProvider ConfigurationProvider { get; } = new();
    public DeviceCatalog Catalog { get; }
    public UserManager UserManager { get; }
    public SchemeService SchemeService { get; }
    public InputService InputService { get; }

    public Action? OnAction { get; set; }

    #endregion

    #region Constructors

    public TestInputSystem(InputPhase triggerPhase = InputPhase.Start, TimeSpan? reactivationTime = null)
    {
        Catalog = new DeviceCatalog([CreatePage(DeviceIdentities.GenericKeyboard), CreatePage(DeviceIdentities.GenericGamepad)]);
        var catalogProvider = new Mock<IDeviceCatalogProvider>();
        catalogProvider.Setup(m => m.GetCatalogAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Out.Success(Catalog));

        Repository.SetupGet(m => m.AllowCustomSchemes).Returns(true);
        Repository.Setup(m => m.GetCustomSchemesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Out.Success<IEnumerable<CustomInputScheme>>([]));
        Repository.Setup(m => m.GetPreferredSchemesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Out.Success<IEnumerable<PreferredInputScheme>>([]));
        Repository.Setup(m => m.SaveCustomInputScheme(It.IsAny<CustomInputScheme>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CustomInputScheme scheme, CancellationToken _) => Out.Success(scheme));
        Repository.Setup(m => m.SavePreferredSchemeAsync(It.IsAny<PreferredInputScheme>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PreferredInputScheme scheme, CancellationToken _) => Out.Success(scheme));
        Repository.Setup(m => m.DeleteCustomSchemeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Out.Success());

        ConfigurationProvider.Configuration = CreateConfiguration(triggerPhase);
        UserManager = new(ConfigurationProvider, Notifier, Repository.Object, Mock.Of<ILogger<UserManager>>());
        SchemeService = new(ConfigurationProvider, Repository.Object, UserManager, Notifier, catalogProvider.Object, Mock.Of<IServiceProvider>(), Mock.Of<ILogger<SchemeService>>());

        var options = TestConfigurationHelper.CreateOptions(new PowerCapabilityOptions() { ReactivationTime = reactivationTime });
        InputService = new([new PowerCapability(options, Mock.Of<ILogger<PowerCapability>>())], ConfigurationProvider, UserManager, SchemeService, catalogProvider.Object,
            Notifier, Mock.Of<IServiceProvider>(), Mock.Of<ILogger<InputService>>());
        InputService.InitializeAsync().GetAwaiter().GetResult();
    }

    #endregion

    #region Helpers

    public void Press(int inputId) => Send(DeviceIdentities.GenericKeyboard, inputId, PowerEvent.Full());

    public void Release(int inputId) => Send(DeviceIdentities.GenericKeyboard, inputId, PowerEvent.Zero());

    public void Send(DeviceIdentity identity, int inputId, PowerEvent powerEvent)
        => Notifier.Notify(new DeviceInputNotification(new RuntimeDeviceIdentifier(identity.TopologyName == DeviceTopologyName.Keyboard ? 1 : 2, identity), inputId, TimeSpan.Zero, powerEvent));

    public void Update(int frames = 1)
    {
        for (var i = 0; i < frames; i++)
        {
            InputService.Update(Frame);
        }
    }

    public CustomInputScheme CreateCustomScheme(string name, int jumpId)
        => new()
        {
            DefinitionName = "OnFoot",
            Name = name,
            DeviceMaps = [CreateDeviceMap(DeviceIdentities.GenericKeyboard, (new InputAction("Jump", new HashSet<InputPhase>(), _ => { }), jumpId))]
        };

    private InputSystemConfiguration CreateConfiguration(InputPhase triggerPhase)
    {
        var onFoot = new ActionDefinition("OnFoot", [CreateAction("Jump", triggerPhase), CreateAction("Move", triggerPhase), CreateAction("Save", triggerPhase)], isDefault: true);
        var vehicle = new ActionDefinition("Vehicle", [CreateAction("Honk", triggerPhase)], isDefault: false);

        var keyboard = new InputConfiguration([DeviceTopologyName.Keyboard]);
        keyboard.AddScheme(CreateOnFootScheme(onFoot, DeviceIdentities.GenericKeyboard, "Keyboard"));
        keyboard.AddScheme(new InputScheme("Vehicle", "VehicleKeyboard", [CreateDeviceMap(DeviceIdentities.GenericKeyboard, (vehicle.GetAction("Honk")!, JumpId))], isDefault: true, isCustom: false));
        var gamepad = new InputConfiguration([DeviceTopologyName.Gamepad]);
        gamepad.AddScheme(CreateOnFootScheme(onFoot, DeviceIdentities.GenericGamepad, "Gamepad"));

        return new InputSystemConfiguration([keyboard, gamepad], [onFoot, vehicle], new InputSystemJoinPolicy() { MaxUsers = 1 }, new([]));
    }

    private InputAction CreateAction(string name, InputPhase triggerPhase)
        => new(name, new HashSet<InputPhase>() { triggerPhase }, context =>
        {
            var details = context.GetInputDetails<PowerDetails>()!;
            Actions.Add(name);
            Powers.Add(details.Power);
            ActivationCounts.Add(details.ActivationCount);
            OnAction?.Invoke();
        });

    private static InputScheme CreateOnFootScheme(ActionDefinition definition, DeviceIdentity identity, string name)
        => new(definition.Name, name, [CreateDeviceMap(identity, (definition.GetAction("Jump")!, JumpId), (definition.GetAction("Move")!, MoveId))],
            [new VirtualInputActionMap(definition.GetAction("Save")!, new PowerCombinationInput([new(identity, FirstCombinationId), new(identity, SecondCombinationId)]))], isDefault: true, isCustom: false);

    private static DeviceInputMap CreateDeviceMap(DeviceIdentity identity, params (InputAction Action, int InputId)[] maps)
        => new()
        {
            DeviceIdentity = identity,
            InputMaps = [.. maps.Select(map => new DeviceInputActionMap(map.Action, map.InputId))]
        };

    private static DevicePage CreatePage(DeviceIdentity identity)
    {
        var inputs = Enumerable.Range(1, 9).Select(id =>
        {
            var input = new Mock<IPowerInput>();
            input.SetupGet(m => m.Id).Returns(id);
            input.SetupGet(m => m.Settings).Returns(new PowerSettings());
            return (IDeviceInput)input.Object;
        }).ToArray();

        var device = new Mock<IDeviceDescriptor>();
        device.SetupGet(m => m.Identity).Returns(identity);
        device.SetupGet(m => m.Inputs).Returns(inputs);
        device.Setup(m => m.GetInput(It.IsAny<long>())).Returns((long id) => inputs.FirstOrDefault(input => input.Id == id));
        return new DevicePage(identity.TopologyName, [device.Object]);
    }

    #endregion
}
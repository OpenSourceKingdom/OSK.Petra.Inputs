# OSK.Petra.Inputs

Turns input from keyboards, mice and gamepads into game actions, such as jump or move, and keeps track of which local player and device each
input came from. The core works with any C# game engine, and the Godot package connects it to Godot.

## Packages

| Package | What it contains |
|---|---|
| `OSK.Petra.Inputs.Abstractions` | Input related data structures and base code, without the input system implementation |
| `OSK.Petra.Inputs` | The core service and input processing layer |
| `OSK.Extensions.Petra.Inputs.Configuration` | Builders that create an input configuration in code, and the `[InputAction]` attribute |
| `OSK.Extensions.Petra.Inputs.Devices` | Input devices and input types, such as keyboards, mice and gamepads |
| `OSK.Petra.Godot.Inputs` | Receives and processes game input in Godot. Godot games only need this one |

Unity3D support is being considered for a future implementation.

## Concepts

- Action: Something a player can do. It's a method that runs when its input is used.
- Action definition: A named set of actions, such as those for walking around.
- Input scheme: Maps the inputs of one or more devices to the actions of a definition, such as a keyboard and mouse scheme.
- User: A local player, with the devices that are paired to them.
- `IInputSystem`: The entry point. It gives access to the users, schemes and notifications, and can pause input.
- `IInputSystemNotifier`: Sends device input into the system, and tells the game what happened, such as a player joining.

## Getting started in Godot

### 1. Write the actions

Every public method that returns `void` and only takes an `IInputEventContext` is an action, named after the method:

```csharp
public class PlayerActions(Player player)
{
    public void Jump(IInputEventContext context) => player.Jump();

    [InputAction(TriggerPhases = [InputPhase.Start, InputPhase.Active, InputPhase.End])]
    public void Accelerate(IInputEventContext context)
    {
        if (context.TryGetInputDetails<PowerDetails>(out var details))
        {
            player.SetThrottle(details.Power);
        }
    }
}
```

### 2. Register the services

This example uses [OSK.Petra.Modules](https://github.com/OpenSourceKingdom/OSK.Petra.Modules), which brings a .NET DI container to Godot:

```csharp
public partial class LevelModule : GameServiceModule, IGameServiceConfigurator
{
    public override ModuleName ModuleName => "Level01";

    public void Configure(IGameModuleServiceBuilder serviceBuilder)
    {
        serviceBuilder.Services.AddLogging();
        serviceBuilder.Services.AddGodotInputSystem();
        serviceBuilder.Services.AddSingleton<PlayerActions>();

        serviceBuilder.AddNode<IInputManager, InputEventManager>();
        serviceBuilder.AddNode<Player>();
    }

    public override void _EnterTree() => GameModuleBootstrapper.Initialize(this);
}
```

- The input system needs logging, so `AddLogging` or [OSK.Petra.Logging](https://github.com/OpenSourceKingdom/OSK.Petra.Logging) is required.
- Every class with actions must be registered, since the input system gets it from the services when an action runs.
- Initialize the module in `_EnterTree`. The input manager already uses its services in its own `_EnterTree`, so `_Ready` is too late.

### 3. Configure the input manager

Add an `InputEventManager` node below the module, and give it an `InputManagerConfiguration` in the inspector:

| Resource | What to set |
|---|---|
| `InputManagerConfiguration` | The number of local players, how players and devices join, and the action definitions |
| `ActionDefinitionResource` | A name, the C# script with the actions, and the input schemes. Mark one definition as default |
| `InputSchemeResource` | A name and the device maps. Mark one scheme as default for each combination of devices |
| `DeviceMapResource` | The device type, then its inputs. Changing the device type clears the inputs |
| `SimpleInputResource` | One key, button or stick axis, and its action |
| `CombinationInputResource` | Several keys or buttons that are held together, and their action |
| `PointerInputResource` | The pointer, such as the mouse movement, and its action |

An action can only have one input in a scheme, and an input can only have one action. For example, `Accelerate` can't be on both W and the up arrow
in the same scheme, but it can be on W in a keyboard scheme and on a trigger in a gamepad scheme.

While a text field has focus, the input manager ignores input so that typing doesn't trigger actions.

## Actions

Use the `[InputAction]` attribute to change the defaults:

| Property | Default | What it does |
|---|---|---|
| `ActionName` | The method name | The name used in schemes. It must be unique within the definition |
| `Description` | None | A description of the action |
| `TriggerPhases` | `Start` | The phases that run the action |
| `ActionGroup` | `0` | A number to suppress several actions together. Use 100 or higher, since lower ones are reserved |

An input goes through these phases:

| Phase | When |
|---|---|
| `Start` | The input was just pressed, until it has been held for `ActiveTimeThreshold` (0.1 seconds by default) |
| `Active` | The input is still held after that |
| `End` | The input was released |

**An action runs on every update while its phase lasts**, not once per phase. With the default threshold, holding a button runs a `Start` action
several times. For actions that should only run once per press, such as jumping, set `ActiveTimeThreshold` to 1 millisecond.

### Reading the input

The `IInputEventContext` of an action contains:

- `UserId`: The player who used the input.
- `DeltaTime`: The time since the last update.
- `Services`: The services of the input system.
- `GetInputDetails<PowerDetails>()`: The `Power` from 0 to 1, `Acceleration` and `Axis` of a key, button, trigger or stick.
- `GetInputFeature<PointerFeature>()`: The pointers of the player, such as the mouse.

```csharp
public class AimActions
{
    [InputAction(TriggerPhases = [InputPhase.Start, InputPhase.Active])]
    public void Aim(IInputEventContext context)
    {
        if (context.TryGetInputFeature<PointerFeature>(out var pointers) && pointers.GetPrimaryPointer() is { } pointer)
        {
            GD.Print($"Aiming at {pointer.Details.CurrentPosition}");
        }
    }
}
```

The velocity and acceleration of a pointer are only tracked when `MaxPositionEntries` is set (`MaxRecordsPerPointer` in Godot).

## Players and devices

A player is created when they first use a device, so there are no users before the first input. These settings control who gets a device:

| Setting | Options |
|---|---|
| `MaxUsers` (`MaxLocalPlayers` in Godot) | The number of local players, 1 by default |
| `UserJoinBehavior` | `DeviceActivation`: using a new device adds a player while there's room. `Manual`: add players with `CreateUser` |
| `DevicePairingBehavior` | `Balanced`: new devices are divided over the players. `Manual`: pair them with `PairDevice` |

With a single player, every device belongs to them, and the active scheme changes when they switch, such as from the keyboard to a gamepad.

Use `IInputSystem.UserManager` to manage the players yourself:

```csharp
var output = inputSystem.UserManager.CreateUser(new UserJoinOptions());
if (output.IsSuccessful)
{
    inputSystem.UserManager.PairDevice(output.Data.Id, deviceIdentifier);
}
```

## Pausing and suppressing input

Set `PauseInput` to stop all actions. An input that's held during the pause must be pressed again afterwards:

```csharp
inputSystem.PauseInput = true;
```

The Godot input manager does this by itself when the game loses focus, and resumes when it gets the focus back.

To stop only some actions, such as movement during a dialogue, suppress their action group:

```csharp
inputSystem.Notifier.Notify(new ModifyActionGroupSuppressionNotification
{
    ActionGroups = [100],
    Suppress = true
});
```

- Send it again with `Suppress = false` to restore the actions.
- Add `UserIds` to only affect some players. Without groups and users, it affects every action.
- In Godot, `BlockPointerWithGui` suppresses the actions in `ActionGroups.Pointer` while the mouse is over the GUI. A control can implement
  `IGuiElement` to decide this for itself.

## Showing which button to press

Get the input for an action from the scheme a player is using, for prompts such as "Press Space to jump":

```csharp
var glyphs = await inputSystem.SchemeService.GetGlyphsForUserActionAsync(userId, "Jump");
var prompt = string.Join(" + ", glyphs.Select(glyph => glyph.Text));
```

It's empty until the player has used a device. Listen for `UserActiveSchemeChangeNotification` to update a prompt when they switch devices.

## Notifications

`IInputSystem.Notifier` has an event for each kind of notification:

| Event | Examples |
|---|---|
| `OnUserNotification` | `UserJoinedNotification`, `UserRemovedNotification`, `UserActiveSchemeChangeNotification` |
| `OnDeviceNotification` | `DevicePairedNotification`, `DeviceStateChangedNotification`, `UnpairedDeviceInputNotification` |
| `OnSystemNotification` | `ActionExecutedNotification`, `InputMonitorStatusChangedNotification` |

```csharp
inputSystem.Notifier.OnUserNotification += notification =>
{
    if (notification is UserJoinedNotification joined)
    {
        GD.Print($"Player {joined.User.Id} joined");
    }
};
```

## Settings

| Setting | Godot resource | Default | What it does |
|---|---|---|---|
| `PowerCapabilityOptions.ActiveTimeThreshold` | `InputPowerSettingsResource` | 0.1 seconds | How long an input is held before it's `Active` |
| `PowerCapabilityOptions.ReactivationTime` | `InputPowerSettingsResource` | None | How long a released input is kept to detect taps. Leave it empty, see the known limitations |
| `PointerCapabilityOptions.MaxPositionEntries` | `PointerSettingsResource` | 0 | How many positions are kept to calculate the velocity of a pointer |

In Godot, set both `DefaultPowerSettings` and `DefaultPointerSettings`, or neither. The power settings are ignored without the pointer settings, and
with only the pointer settings no input works at all. When using
`InputPowerSettingsResource`, fill in all of its values. For `TapReactivationTime`, add a `NullableTimeSpan` without a value.

## Configuring in code

The builder creates the same configuration without resources, such as for another engine or a test:

```csharp
var configuration = InputSystemConfigurationFactory.Create(config => config
    .WithJoinPolicy(new InputSystemJoinPolicy { MaxUsers = 2 })
    .WithCapabilityOptions<PowerCapabilityOptions>(options => options.ActiveTimeThreshold = TimeSpan.FromMilliseconds(1))
    .WithDefinition<PlayerActions>("Player", definition => definition
        .MakeDefault()
        .WithScheme("Keyboard", scheme => scheme
            .MakeDefault()
            .WithMap(DeviceIdentities.GenericKeyboard, KeyboardKeyInput.GetId(Key.Space), "Jump")
            .WithVirtualInput(new PowerCombinationInput(
            [
                new(DeviceIdentities.GenericKeyboard, KeyboardKeyInput.GetId(Key.Shift)),
                new(DeviceIdentities.GenericKeyboard, KeyboardKeyInput.GetId(Key.W))
            ]), "Accelerate"))));
```

`InitializeAsync` throws an `InputSystemValidationException` that explains what's wrong if the configuration isn't valid.

## Using another engine

1. Describe the supported devices and their inputs in an `IDeviceProvider`. `OSK.Extensions.Petra.Inputs.Devices` has base classes for them.
2. Register the system with `services.AddInputSystem(config => config.WithDeviceProvider<MyDeviceProvider>())`, along with logging.
3. Call `IInputSystem.InitializeAsync` with a configuration.
4. Send each input to `IInputSystem.Notifier` as a `DeviceInputNotification`, with a `PowerEvent` or `PointerEvent`.
5. Call `IInputSystem.Update` every frame, so that held inputs keep running their actions.

## Known limitations

- Changing a player's definition with `SetActiveDefinition` doesn't change their scheme, so the actions of the old definition keep running. Only one
  scheme can be the default for a combination of devices, even across definitions.
- Stick axes only report right and down. Left and up are reported as no power.
- Combinations don't work on gamepads that report their own name, such as an Xbox controller.
- Taps can't be counted. `PowerDetails.ActivationCount` also increases while an input is held, and with a `ReactivationTime`, pressing an input again
  within that time counts as another release.
- Rebinding isn't finished. The scheme editor can't save a new scheme yet, and a custom scheme can't be used as a player's preferred scheme.

For more information on the project architecture, please see related information on the design in the [Hub](https://opensourcekingdom.github.io/OSK.Hub/).

# Documentation
A [Docs Page](https://opensourcekingdom.github.io/OSK.Petra.Inputs/index.html) is available to help with code search

# Contributions and Issues
Any and all contributions are appreciated! Please be sure to follow the branch naming convention OSK-{issue number}-{deliminated}-{branch}-{name} as current workflows rely on it for automatic issue closure. Please submit issues for discussion and tracking using the github issue tracker.

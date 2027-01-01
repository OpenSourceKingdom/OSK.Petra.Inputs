# Overview

## Packages

| Package | What it contains |
|---|---|
| `OSK.Petra.Inputs.Abstractions` | Input related data structures and base code, without the input system implementation |
| `OSK.Petra.Inputs` | The core service and input processing layer |
| `OSK.Extensions.Petra.Inputs.Configuration` | Configuration builders and setup to create input configurations |
| `OSK.Extensions.Petra.Inputs.Devices` | Input devices and input types, such as keyboards, mice and gamepads |
| `OSK.Petra.Godot.Inputs` | Receives and processes game input in Godot |

Unity3D support is being considered for a future implementation.

## Godot

The Godot package provides a way to both configure and run an input system, using an `IInputManager`. An `InputEventManager` is the only
script necessary to run and process Godot InputEvents with the Petra input system.

To fully utilize the package in a Godot scene:

1. Use a DI container and add the required services using `AddGodotInputSystem`. See [OSK.Petra.Modules](https://github.com/OpenSourceKingdom/OSK.Petra.Modules)
   to use a .NET native DI container in Godot.
2. Add an input manager to the scene. `InputEventManager` is one such implementation.
3. Configure the input system for your scene's needs, such as local players, join behavior and action definitions.

For more information on the project architecture, please see related information on the design in the [Hub](https://opensourcekingdom.github.io/OSK.Hub/).

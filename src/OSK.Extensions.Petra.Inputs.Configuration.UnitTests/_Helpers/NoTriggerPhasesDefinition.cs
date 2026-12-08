using OSK.Extensions.Petra.Inputs.Configuration.Attributes;
using OSK.Petra.Inputs.Abstractions.Runtime;

namespace OSK.Extensions.Petra.Inputs.Configuration.UnitTests._Helpers;

internal class NoTriggerPhasesDefinition
{
    [InputAction(ActionName = "NoPhases")]
    public void MarkedMethod(IInputEventContext context) { }
}

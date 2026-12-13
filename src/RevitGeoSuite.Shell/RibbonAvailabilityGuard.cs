using System;

namespace RevitGeoSuite.Shell;

// Free of Revit types so tests can run it without loading RevitAPIUI, which only Revit can load.
internal static class RibbonAvailabilityGuard
{
    // Revit loads AvailabilityClassName from the command's assembly, so a mismatch only surfaces
    // as a TypeLoadException dialog when Revit evaluates the button. Fail at registration instead.
    internal static void ValidateAssembly(string commandId, Type commandType, Type? availabilityType)
    {
        if (availabilityType != null && availabilityType.Assembly != commandType.Assembly)
        {
            throw new InvalidOperationException(
                $"Ribbon button '{commandId}': availability class {availabilityType.FullName} is in " +
                $"{availabilityType.Assembly.GetName().Name} but its command {commandType.FullName} is in " +
                $"{commandType.Assembly.GetName().Name}. Revit resolves both from the command's assembly.");
        }
    }
}

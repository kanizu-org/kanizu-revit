using System;
using System.Threading.Tasks;

namespace RevitGeoSuite.FloorPlanExport.Export;

/// <summary>
/// Removes the temporary 3D views an export created when the export stops before its own
/// final callback could remove them.
/// </summary>
public static class ExportTempViewCleanup
{
    /// <summary>
    /// Runs <paramref name="cleanup"/> for an export that stopped with <paramref name="stopReason"/>
    /// and returns the exception the export should end with: <paramref name="stopReason"/> itself,
    /// or, when the cleanup failed too, an error that names both.
    /// </summary>
    /// <remarks>
    /// The cleanup goes through <see cref="IRevitThreadInvoker.InvokeCleanupAsync"/>, not the
    /// export's ordinary callbacks: those refuse to run once the user switched to another model,
    /// and the export's own model still holds the views.
    /// </remarks>
    public static async Task<Exception> AfterStopAsync(IRevitThreadInvoker revitInvoker, Action cleanup, Exception stopReason)
    {
        try
        {
            await revitInvoker.InvokeCleanupAsync(cleanup).ConfigureAwait(false);
            return stopReason;
        }
        catch (Exception cleanupError)
        {
            return new InvalidOperationException(
                $"The export stopped ({stopReason.Message}), and its temporary 3D views could not be removed from the model: " +
                $"{cleanupError.Message} Delete the export's temporary 3D views from the model by hand.",
                new AggregateException(stopReason, cleanupError));
        }
    }
}

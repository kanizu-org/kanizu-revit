using System;
using System.Threading;

namespace RevitGeoSuite.PlateauImport;

// Per-feature solids and 3D Tiles stage several transactions under a single undo group.
internal static class PlateauImportCommit
{
    internal static T InGroup<T>(Func<T> stage, Action assimilate, Action rollBack, CancellationToken ct, Func<bool>? tryCommit)
    {
        try
        {
            T result = stage();
            ct.ThrowIfCancellationRequested();
            if (tryCommit?.Invoke() == false) throw new OperationCanceledException(ct);
            assimilate();
            return result;
        }
        catch
        {
            rollBack();
            throw;
        }
    }
}

using System;
using System.IO;
using System.Threading.Tasks;
using RevitGeoSuite.Core.Credentials;
using RevitGeoSuite.SharedUI.Shell;
using RevitGeoSuite.SharedUI.Web.Contracts;
using RevitGeoSuite.Shell.Updates;

namespace RevitGeoSuite.Shell.Handlers;

/// <summary><c>updates.check</c>: Settings' Check now, on the same updater as the ribbon's Updates button.</summary>
public sealed class UpdatesCheckHandler : IRpcHandler
{
    public string Method => "updates.check";

    public async Task<object?> HandleAsync(object? payload) =>
        await SelfUpdater.Instance.CheckFromSettingsAsync().ConfigureAwait(false);
}

/// <summary><c>revitTheme.get</c>: Revit's light or dark UI theme, for Settings' Match Revit.</summary>
public sealed class RevitThemeGetHandler : IRpcHandler
{
    public string Method => "revitTheme.get";

    public async Task<object?> HandleAsync(object? payload) =>
        new RevitTheme { Theme = await RevitContext.Instance.InvokeAsync(_ => RevitUiTheme.Current()).ConfigureAwait(false) };
}

/// <summary>The Cesium ion token the online imports use: the one saved in Settings, else an environment variable for headless runs.</summary>
internal static class CesiumIonToken
{
    public static string Resolve()
    {
        string? token = new CesiumIonTokenStore().Load();
        if (!string.IsNullOrWhiteSpace(token))
        {
            return token!;
        }

        foreach (string variable in new[] { "KANIZU_CESIUM_ION_TOKEN", "REVITGEOSUITE_CESIUM_ION_TOKEN" })
        {
            string? value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value!.Trim();
            }
        }

        return string.Empty;
    }

    public static CesiumIonTokenStatus Status(CesiumIonTokenStore store) =>
        new() { HasToken = store.Load() is not null };
}

public sealed class CesiumIonTokenGetHandler : IRpcHandler
{
    public string Method => "cesiumIon.token.get";

    public Task<object?> HandleAsync(object? payload) =>
        Task.FromResult<object?>(CesiumIonToken.Status(new CesiumIonTokenStore()));
}

public sealed class CesiumIonTokenSetHandler : IRpcHandler
{
    public string Method => "cesiumIon.token.set";

    public Task<object?> HandleAsync(object? payload)
    {
        CesiumIonTokenSetRequest request = CesiumExportSupport.ReadPayload<CesiumIonTokenSetRequest>(payload);
        var store = new CesiumIonTokenStore();
        try
        {
            if (request.IfAbsent)
            {
                store.SaveIfAbsent(request.Token);
            }
            else
            {
                store.Save(request.Token);
            }
        }
        catch (ArgumentException ex)
        {
            throw new RpcFailureException(CesiumIonTokenStatus.InvalidCode, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
        {
            // The message names the file or the DPAPI failure, never the token.
            throw new RpcFailureException(CesiumIonTokenStatus.UnavailableCode, ex.Message);
        }

        return Task.FromResult<object?>(CesiumIonToken.Status(store));
    }
}

public sealed class CesiumIonTokenClearHandler : IRpcHandler
{
    public string Method => "cesiumIon.token.clear";

    public Task<object?> HandleAsync(object? payload)
    {
        var store = new CesiumIonTokenStore();
        try
        {
            store.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RpcFailureException(CesiumIonTokenStatus.UnavailableCode, ex.Message);
        }

        return Task.FromResult<object?>(CesiumIonToken.Status(store));
    }
}

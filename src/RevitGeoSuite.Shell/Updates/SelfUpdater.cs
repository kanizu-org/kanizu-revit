using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitGeoSuite.Core.Updates;
using RevitGeoSuite.SharedUI.Localization;
using RevitGeoSuite.SharedUI.Web.Contracts;

namespace RevitGeoSuite.Shell.Updates;

/// <summary>
/// Checks GitHub for a newer Kanizu Revit, asks before anything is installed, downloads the installer
/// for this Revit year and checks its minisign signature, and runs it after Revit exits.
/// Network work runs on the thread pool; every dialog is shown from Revit's Idling event.
/// </summary>
internal sealed class SelfUpdater
{
    private const long MaxInstallerBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

    private readonly ConcurrentQueue<Action> _dialogs = new();
    private readonly UpdateFolder _folder = new();
    private readonly UpdateSettingsStore _settings = new();
    private readonly Lazy<HttpClient> _http = new(CreateHttpClient);
    private readonly UpdateGate _gate = new();

    /// <summary>The installer the user chose to install, once its signature checked. Read at shutdown.</summary>
    private volatile VerifiedInstaller? _installOnExit;

    public static SelfUpdater Instance { get; } = new();

    public void Attach(UIControlledApplication application, bool checkAtStartup)
    {
        application.Idling += OnIdling;
        string? blocker = Blocker();
        if (!checkAtStartup || blocker is not null)
        {
            Trace.WriteLine($"Kanizu Revit update check skipped at startup. {blocker}");
            return;
        }

        Start(manual: false);
    }

    /// <summary>Called from OnShutdown: starts the accepted installer once Revit has exited.</summary>
    public void Detach(UIControlledApplication application)
    {
        application.Idling -= OnIdling;
        try
        {
            LaunchInstallOnExit();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Could not start the Kanizu Revit update after exit: {ex}");
        }
    }

    /// <summary>The ribbon button. Runs on Revit's thread; the answer always comes as a dialog.</summary>
    public void CheckNow()
    {
        string? blocker = Blocker();
        if (blocker is not null)
        {
            Show(TaskDialogIcon.TaskDialogIconWarning, blocker, null);
            return;
        }

        if (_installOnExit is VerifiedInstaller armed)
        {
            Show(TaskDialogIcon.TaskDialogIconInformation, Format("Update.Pending", armed.Version), null);
            return;
        }

        if (!Start(manual: true))
        {
            Show(TaskDialogIcon.TaskDialogIconInformation, Text("Update.Busy"), null);
        }
    }

    /// <summary>Why this build cannot update itself, or null when it can.</summary>
    private static string? Blocker()
    {
        if (BuildStamp.ReleaseVersion is null || BuildStamp.RevitYear is null)
        {
            return Text("Update.DevBuild");
        }

        return ReleaseKey.Current is null ? Format("Update.NoReleaseKey", LatestRelease.PageUrl) : null;
    }

    /// <summary>
    /// Settings, Updates, Check now. Answers with what the check found; an update to install is still offered in the
    /// same dialog as the ribbon's, so nothing is installed without the user's OK.
    /// </summary>
    public async Task<UpdatesCheckResponse> CheckFromSettingsAsync()
    {
        var response = new UpdatesCheckResponse
        {
            CurrentVersion = BuildStamp.ReleaseVersion?.ToString() ?? string.Empty,
            RevitYear = BuildStamp.RevitYear ?? string.Empty,
            ReleasesUrl = LatestRelease.PageUrl,
        };

        if (BuildStamp.ReleaseVersion is null || BuildStamp.RevitYear is null)
        {
            response.Status = UpdatesCheckResponse.DevBuild;
            return response;
        }

        if (ReleaseKey.Current is null)
        {
            response.Status = UpdatesCheckResponse.NoReleaseKey;
            return response;
        }

        if (_installOnExit is VerifiedInstaller armed)
        {
            response.Status = UpdatesCheckResponse.Pending;
            response.LatestVersion = armed.Version.ToString();
            return response;
        }

        if (!_gate.TryStartCheck())
        {
            response.Status = UpdatesCheckResponse.Busy;
            return response;
        }

        UpdateCheckOutcome? outcome = null;
        try
        {
            // Off Revit's thread: reading a downloaded installer checks its signature over the whole file.
            (outcome, _) = await Task.Run(() => CheckAsync(manual: true)).ConfigureAwait(false);
        }
        finally
        {
            _gate.FinishCheck(Offers(outcome));
        }

        if (Offers(outcome))
        {
            EnqueueOffer(outcome);
        }

        response.Status = outcome.Kind switch
        {
            UpdateCheckKind.Available => UpdatesCheckResponse.Available,
            UpdateCheckKind.Ready => UpdatesCheckResponse.Ready,
            UpdateCheckKind.NoInstallerForYear => UpdatesCheckResponse.NoInstallerForYear,
            UpdateCheckKind.Failed => UpdatesCheckResponse.Failed,
            _ => UpdatesCheckResponse.UpToDate,
        };
        response.LatestVersion = outcome.Latest?.ToString() ?? string.Empty;
        return response;
    }

    private bool Start(bool manual)
    {
        if (!_gate.TryStartCheck())
        {
            return false;
        }

        Task.Run(async () =>
        {
            UpdateCheckOutcome? outcome = null;
            string? failure = null;
            try
            {
                (outcome, failure) = await CheckAsync(manual).ConfigureAwait(false);
            }
            finally
            {
                _gate.FinishCheck(Offers(outcome));
            }

            Report(outcome, failure, manual);
        });
        return true;
    }

    /// <summary>Whether the check queues an offer, which holds the update gate until the user answers it.</summary>
    private static bool Offers(UpdateCheckOutcome? outcome) =>
        outcome?.Kind is UpdateCheckKind.Available or UpdateCheckKind.Ready;

    private async Task<(UpdateCheckOutcome Outcome, string? Failure)> CheckAsync(bool manual)
    {
        ReleaseVersion current = BuildStamp.ReleaseVersion!.Value;
        string year = BuildStamp.RevitYear!;
        MinisignPublicKey key = ReleaseKey.Current!;
        ReleaseVersion? skipped = manual ? null : _settings.LoadSkipped();

        VerifiedInstaller? pending = null;
        try
        {
            pending = _folder.FindPending(current, year, key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Could not read the Kanizu Revit updates folder: {ex}");
        }

        LatestRelease? latest = null;
        string? failure = null;
        try
        {
            using var timeout = new CancellationTokenSource(CheckTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestRelease.ApiUrl);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using HttpResponseMessage response = await _http.Value.SendAsync(request, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            latest = LatestRelease.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false), year);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or FormatException)
        {
            failure = ex.Message;
            Trace.WriteLine($"Kanizu Revit update check failed: {ex.Message}");
        }

        return (UpdateCheckOutcome.Decide(current, latest, pending, skipped), failure);
    }

    /// <summary>The ribbon's answer. A startup check speaks only when there is something to install.</summary>
    private void Report(UpdateCheckOutcome outcome, string? failure, bool manual)
    {
        switch (outcome.Kind)
        {
            case UpdateCheckKind.Available:
            case UpdateCheckKind.Ready:
                EnqueueOffer(outcome);
                break;
            case UpdateCheckKind.Failed when manual:
                _dialogs.Enqueue(() => Show(
                    TaskDialogIcon.TaskDialogIconWarning,
                    Text("Update.CheckFailed"),
                    Format("Update.CheckFailedDetail", LatestRelease.PageUrl) + Environment.NewLine + Environment.NewLine + failure));
                break;
            case UpdateCheckKind.UpToDate when manual:
                _dialogs.Enqueue(() => Show(TaskDialogIcon.TaskDialogIconInformation, Format("Update.UpToDate", outcome.Current), null));
                break;
            case UpdateCheckKind.NoInstallerForYear when manual:
                _dialogs.Enqueue(() => Show(TaskDialogIcon.TaskDialogIconInformation, Format("Update.NoInstallerForYear", outcome.Latest!.Value, BuildStamp.RevitYear!), null));
                break;
        }
    }

    private void EnqueueOffer(UpdateCheckOutcome outcome)
    {
        ReleaseVersion version = outcome.Latest!.Value;
        _dialogs.Enqueue(() => Offer(version, outcome.Current, outcome.Offer, outcome.Ready));
    }

    private void OnIdling(object? sender, IdlingEventArgs e)
    {
        while (_dialogs.TryDequeue(out Action? show))
        {
            try
            {
                show();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Kanizu Revit update dialog failed: {ex}");
            }
        }
    }

    private void Offer(ReleaseVersion version, ReleaseVersion current, UpdateOffer? offer, VerifiedInstaller? ready)
    {
        bool downloading = false;
        try
        {
            downloading = AskToInstall(version, current, offer, ready);
        }
        finally
        {
            if (!downloading)
            {
                _gate.CloseOffer();
            }
        }
    }

    /// <returns>True when the user chose Install and a download now holds the update gate.</returns>
    private bool AskToInstall(ReleaseVersion version, ReleaseVersion current, UpdateOffer? offer, VerifiedInstaller? ready)
    {
        if (_installOnExit is VerifiedInstaller armed && armed.Version >= version)
        {
            return false;
        }

        var dialog = new TaskDialog(Text("Update.Title"))
        {
            MainIcon = TaskDialogIcon.TaskDialogIconInformation,
            MainInstruction = Format(ready is null ? "Update.Available" : "Update.Downloaded", version, current),
            MainContent = Text("Update.Question"),
        };
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, Text("Update.Install"), Text(ready is null ? "Update.InstallDetail" : "Update.InstallDetailReady"));
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, Text("Update.Later"), Text("Update.LaterDetail"));
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink3, Text("Update.Skip"), Format("Update.SkipDetail", version));

        switch (dialog.Show())
        {
            case TaskDialogResult.CommandLink1 when ready is not null:
                _installOnExit = ready;
                break;
            case TaskDialogResult.CommandLink1 when offer is not null:
                return StartDownload(offer);
            case TaskDialogResult.CommandLink3:
                Skip(version);
                break;
        }

        return false;
    }

    private void Skip(ReleaseVersion version)
    {
        try
        {
            _settings.SaveSkipped(version);
            _folder.Discard(BuildStamp.RevitYear!, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Could not save the skipped Kanizu Revit version: {ex}");
        }
    }

    private bool StartDownload(UpdateOffer offer)
    {
        if (!_gate.TryStartDownload())
        {
            Show(TaskDialogIcon.TaskDialogIconInformation, Text("Update.Busy"), null);
            return false;
        }

        Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(DownloadTimeout);
                VerifiedInstaller installer = await _folder.DownloadAsync(offer, ReleaseKey.Current!, DownloadAsync, timeout.Token).ConfigureAwait(false);
                _installOnExit = installer;
            }
            catch (UpdateVerificationException ex)
            {
                Trace.WriteLine(ex.Message);
                _dialogs.Enqueue(() => Show(TaskDialogIcon.TaskDialogIconError, Text("Update.SignatureFailed"), null));
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Kanizu Revit update download failed: {ex}");
                _dialogs.Enqueue(() => Show(TaskDialogIcon.TaskDialogIconWarning, Text("Update.DownloadFailed"), ex.Message));
            }
            finally
            {
                _gate.FinishDownload();
            }
        });
        return true;
    }

    private async Task DownloadAsync(Uri url, Stream destination, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http.Value
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxInstallerBytes)
        {
            throw new HttpRequestException($"{url} is larger than {MaxInstallerBytes} bytes.");
        }

        using Stream body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxInstallerBytes)
            {
                throw new HttpRequestException($"{url} is larger than {MaxInstallerBytes} bytes.");
            }

            await destination.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
        }
    }

    private void LaunchInstallOnExit()
    {
        if (_installOnExit is not VerifiedInstaller accepted || ReleaseKey.Current is not MinisignPublicKey key)
        {
            return;
        }

        // The installer sat in a folder the user can write to while Revit ran, so it is checked again.
        VerifiedInstaller? installer = UpdateFolder.Check(accepted.Path, Path.GetFileName(accepted.Path), accepted.Version, key, out SignatureCheck check);
        if (installer is null)
        {
            Trace.WriteLine($"The Kanizu Revit {accepted.Version} installer no longer checks ({check}); it was deleted.");
            return;
        }

        string script = InstallOnExitScript.Build(Process.GetCurrentProcess().Id, installer);
        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        Process.Start(new ProcessStartInfo(powershell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + InstallOnExitScript.Encode(script))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })?.Dispose();
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("KanizuRevit", BuildStamp.ReleaseVersion?.ToString() ?? "dev"));
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue($"(Revit {BuildStamp.RevitYear})"));
        return client;
    }

    private static void Show(TaskDialogIcon icon, string instruction, string? content)
    {
        var dialog = new TaskDialog(Text("Update.Title"))
        {
            MainIcon = icon,
            MainInstruction = instruction,
            MainContent = content ?? string.Empty,
        };
        dialog.Show();
    }

    private static string Text(string key) => UiLocalizer.Instance.Get(key);

    private static string Format(string key, params object[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, Text(key), args);
}

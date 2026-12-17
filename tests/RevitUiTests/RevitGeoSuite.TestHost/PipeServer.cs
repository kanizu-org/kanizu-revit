using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitGeoSuite.TestHost;

/// <summary>
/// One client at a time on a named pipe that only the signed-in user can open. Each request is one
/// line of JSON, <c>{"cmd": "...", ...}</c>; each reply is one line, <c>{"ok": true, ...}</c> or
/// <c>{"ok": false, "error": "..."}</c>.
/// </summary>
internal sealed class PipeServer
{
    public const string PipeName = "RevitGeoSuite.TestHost";

    private static readonly JsonSerializerSettings ReplySettings = new() { Converters = { new RoundTripDoubleConverter() } };

    private readonly Func<Dictionary<string, object?>, Dictionary<string, object?>> handle;
    private readonly Action onDisconnect;
    private volatile bool stopping;
    private Thread? thread;
    private NamedPipeServerStream? current;

    public PipeServer(Func<Dictionary<string, object?>, Dictionary<string, object?>> handle, Action onDisconnect)
    {
        this.handle = handle;
        this.onDisconnect = onDisconnect;
    }

    public void Start()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "RevitGeoSuite.TestHost pipe" };
        thread.Start();
    }

    public void Stop()
    {
        stopping = true;
        try { current?.Dispose(); } catch { }
    }

    private void Run()
    {
        while (!stopping)
        {
            try
            {
                using NamedPipeServerStream pipe = Create();
                current = pipe;
                pipe.WaitForConnection();
                Serve(pipe);
            }
            catch (Exception ex) when (!stopping)
            {
                Trace.WriteLine($"RevitGeoSuite.TestHost pipe: {ex}");
                Thread.Sleep(500);
            }
            catch
            {
                return;
            }
            finally
            {
                onDisconnect();
            }
        }
    }

    private static NamedPipeServerStream Create()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
#if NETFRAMEWORK
        return new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None, 1 << 16, 1 << 16, security);
#else
        return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None, 1 << 16, 1 << 16, security);
#endif
    }

    private void Serve(NamedPipeServerStream pipe)
    {
        var utf8 = new UTF8Encoding(false);
        using var reader = new StreamReader(pipe, utf8, false, 1 << 16, leaveOpen: true);
        using var writer = new StreamWriter(pipe, utf8, 1 << 16, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        string? line;
        while (!stopping && (line = reader.ReadLine()) != null)
        {
            if (line.Trim().Length == 0)
            {
                continue;
            }

            Dictionary<string, object?> reply;
            try
            {
                var request = ParseRequest(line);
                reply = handle(request);
            }
            catch (Exception ex)
            {
                reply = Commands.Fail(ex);
            }

            writer.WriteLine(JsonConvert.SerializeObject(reply, ReplySettings));
        }
    }

    /// <summary>
    /// The request as plain values: objects as <c>Dictionary&lt;string, object?&gt;</c>, arrays as lists, numbers as
    /// <c>long</c> or <c>double</c>. Text that looks like a date stays text.
    /// </summary>
    internal static Dictionary<string, object?> ParseRequest(string line)
    {
        using var reader = new JsonTextReader(new StringReader(line)) { DateParseHandling = DateParseHandling.None };
        return JToken.ReadFrom(reader) switch
        {
            JObject request => (Dictionary<string, object?>)Plain(request)!,
            JValue { Type: JTokenType.Null } => new Dictionary<string, object?>(),
            _ => throw new ArgumentException("A request must be a JSON object."),
        };
    }

    private static object? Plain(JToken token) => token switch
    {
        JObject item => item.Properties().ToDictionary(property => property.Name, property => Plain(property.Value)),
        JArray items => items.Select(Plain).ToList(),
        JValue value => value.Value,
        _ => throw new ArgumentException($"Unexpected JSON {token.Type}."),
    };

    /// <summary>Writes a whole double as <c>3</c>, not <c>3.0</c>, as the test runner reads integer fields.</summary>
    private sealed class RoundTripDoubleConverter : JsonConverter<double>
    {
        public override void WriteJson(JsonWriter writer, double value, JsonSerializer serializer) =>
            writer.WriteRawValue(value.ToString("R", CultureInfo.InvariantCulture));

        public override double ReadJson(JsonReader reader, Type objectType, double existingValue, bool hasExistingValue, JsonSerializer serializer) =>
            throw new NotSupportedException();

        public override bool CanRead => false;
    }
}

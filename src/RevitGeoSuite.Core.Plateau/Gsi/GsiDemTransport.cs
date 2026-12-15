using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace RevitGeoSuite.Core.Plateau.Gsi;

/// <summary>Fetches one GSI tile. Tests replace it; nothing else in the GSI path touches the network.</summary>
public interface IGsiDemTransport
{
    /// <summary>
    /// The response to a GET of <paramref name="url"/>, reading at most <paramref name="maxBytes"/> bytes.
    /// Throws <see cref="GsiDemTransportException"/> when the request fails and
    /// <see cref="OperationCanceledException"/> only when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    Task<GsiDemResponse> GetAsync(Uri url, int maxBytes, CancellationToken cancellationToken);
}

public enum GsiDemResponseKind
{
    Found,
    NotFound,
    TooLarge,
}

public sealed class GsiDemResponse
{
    private GsiDemResponse(GsiDemResponseKind kind, byte[] bytes)
    {
        Kind = kind;
        Bytes = bytes;
    }

    public static GsiDemResponse NotFound { get; } = new GsiDemResponse(GsiDemResponseKind.NotFound, Array.Empty<byte>());

    public static GsiDemResponse TooLarge { get; } = new GsiDemResponse(GsiDemResponseKind.TooLarge, Array.Empty<byte>());

    public GsiDemResponseKind Kind { get; }

    public byte[] Bytes { get; }

    public static GsiDemResponse Found(byte[] bytes) => new GsiDemResponse(GsiDemResponseKind.Found, bytes ?? throw new ArgumentNullException(nameof(bytes)));
}

/// <summary>A failed tile request. <see cref="Offline"/> is true when no server answered (connection or timeout).</summary>
public sealed class GsiDemTransportException : Exception
{
    public GsiDemTransportException(string message, bool offline, Exception? inner = null)
        : base(message, inner)
    {
        Offline = offline;
    }

    public bool Offline { get; }
}

/// <summary>GSI tiles over a shared <see cref="HttpClient"/>, one request per call and no retries.</summary>
public sealed class GsiDemHttpTransport : IGsiDemTransport
{
    private static readonly Lazy<HttpClient> SharedClient = new(CreateClient, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly HttpClient httpClient;

    public GsiDemHttpTransport()
        : this(SharedClient.Value)
    {
    }

    public GsiDemHttpTransport(HttpClient httpClient)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task<GsiDemResponse> GetAsync(Uri url, int maxBytes, CancellationToken cancellationToken)
    {
        if (url is null) throw new ArgumentNullException(nameof(url));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using HttpResponseMessage response = await httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return GsiDemResponse.NotFound;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new GsiDemTransportException($"GSI answered HTTP {(int)response.StatusCode} for {url}.", offline: false);
            }

            if (response.Content.Headers.ContentLength > maxBytes)
            {
                return GsiDemResponse.TooLarge;
            }

            using Stream body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[81920];
            while (true)
            {
                int read = await body.ReadAsync(chunk, 0, chunk.Length, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return GsiDemResponse.Found(buffer.ToArray());
                }

                if (buffer.Length + read > maxBytes)
                {
                    return GsiDemResponse.TooLarge;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new GsiDemTransportException($"The request for {url} timed out.", offline: true, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new GsiDemTransportException($"Could not reach GSI for {url}: {ex.Message}", offline: true, ex);
        }
        catch (IOException ex)
        {
            throw new GsiDemTransportException($"The download of {url} broke off: {ex.Message}", offline: false, ex);
        }
    }

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler();
        if (handler.SupportsAutomaticDecompression)
        {
            handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        }

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
    }
}

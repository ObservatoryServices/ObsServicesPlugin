using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Logging;

/// <summary>
/// Posts what the <see cref="LogSpool"/> holds to <c>POST /agent/{site}/logs</c> (protocol v8), a gzip batch at a
/// time, oldest stream first: a run the last process left, the detail of one that crashed, then this run. Each
/// batch is dropped from the spool once the service acknowledges it; a batch that fails is sent again later. The
/// service's hints are honoured: <c>floor</c> (its budget is spent; send only warnings and errors until it lifts)
/// and <c>retry_after_s</c>. Runs on its own HTTP connection, so the agent socket never carries bulk. Posts go to the node the agent
/// is connected to (v14: <see cref="Moved"/>); one that makes no progress for <see cref="StallTimeout"/> is given up and sent again.
/// </summary>
public sealed class LogShipper {
    private readonly LogSpool spool;
    private readonly HttpClient http;
    private readonly string siteId;
    private readonly string token;
    private volatile Uri url;
    private volatile bool moved;
    private double retryAt = double.NegativeInfinity;
    private TimeSpan backoff;

    /// <param name="http">The client posts go out on; its own timeout should be infinite (<see cref="StallTimeout"/> is what gives a post up).</param>
    public LogShipper(LogSpool spool, HttpClient http, string baseUrl, string siteId, string token) {
        this.spool = spool;
        this.http = http;
        this.siteId = siteId;
        this.token = token;
        url = LogsUrl(baseUrl);
        backoff = RetryMin;
    }

    private Uri LogsUrl(string baseUrl) => new($"{baseUrl.TrimEnd('/')}/agent/{Uri.EscapeDataString(siteId)}/logs");

    /// <summary>Where batches are posted.</summary>
    public Uri Url => url;

    /// <summary>A post that makes no progress for this long is given up, and sent again (v14: 20 s).</summary>
    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The agent is connected again, to another node or the same one (protocol v14): batches go to <paramref name="baseUrl"/> from now,
    /// at once.
    /// </summary>
    public void Moved(string baseUrl) {
        url = LogsUrl(baseUrl);
        retryAt = double.NegativeInfinity;
        backoff = RetryMin;
        moved = true;
        spool.Pending.Set();
    }

    /// <summary>Lines wait at most this long before they are posted.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Post sooner when this many bytes of lines wait.</summary>
    public long BatchTrigger { get; set; } = 512 * 1024;

    /// <summary>One batch holds about this much before gzip (the service takes 32 MiB unpacked, 4 MiB packed).</summary>
    public int BatchRawBytes { get; set; } = 2 << 20;

    /// <summary>After a failure, the wait before the next try doubles from this to <see cref="RetryMax"/>.</summary>
    public TimeSpan RetryMin { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan RetryMax { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Called with the shipper's own notes (a failed post, a floor from the service). Never routed into the spool by the shipper itself.</summary>
    public Action<LogLevel, string>? Log { get; set; }

    /// <summary>Lines the service acknowledged since this shipper started.</summary>
    public long Sent { get; private set; }

    /// <summary>Batches posted and acknowledged.</summary>
    public long Batches { get; private set; }

    /// <summary>When the service last acknowledged a batch (unix seconds), or 0.</summary>
    public double LastAckAt { get; private set; }

    /// <summary>The last failure, or null while posts go through.</summary>
    public string? LastError { get; private set; }

    public event Action? Changed;

    /// <summary>Ship until cancelled. Exceptions from the network are retried, never thrown.</summary>
    public async Task RunAsync(CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            // a batch leaves every Interval, or sooner once enough waits; a single line never wakes a post of its own
            var deadline = DateTime.UtcNow + Interval;

            try {
                while (spool.PendingBytes < BatchTrigger && DateTime.UtcNow < deadline && !moved) {
                    await spool.Pending.WaitAsync(deadline - DateTime.UtcNow, ct).ConfigureAwait(false);
                    spool.Pending.Reset();
                }
            } catch (TimeoutException) {
            } catch (ArgumentOutOfRangeException) {
                // the deadline passed between the check and the wait
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                break;
            }

            spool.Pending.Reset();
            moved = false;
            var now = Timestamp.Now();

            if (now < retryAt) {
                try {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(retryAt - now, Interval.TotalSeconds)), ct).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    break;
                }

                continue;
            }

            try {
                await ShipOnceAsync(ct).ConfigureAwait(false);
                backoff = RetryMin;
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                break;
            } catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) {
                Fail($"logs: {Describe(e)}; retrying in {backoff.TotalSeconds:0}s", backoff);
            }
        }
    }

    /// <summary>One pass over every stream with lines waiting. Exposed for tests; <see cref="RunAsync"/> calls it.</summary>
    public async Task ShipOnceAsync(CancellationToken ct) {
        foreach (var stream in spool.Streams()) {
            while (true) {
                var batch = spool.Next(stream, BatchRawBytes);

                if (batch == null) {
                    break;
                }

                if (batch.Lines.Count == 0) {
                    spool.Taken(batch);

                    if (!batch.More) {
                        break;
                    }

                    continue;
                }

                var ack = await PostAsync(batch, ct).ConfigureAwait(false);

                if (ack == null) {
                    return; // told to wait: the rest keeps
                }

                spool.Taken(batch);
                Sent += batch.Lines.Count;
                Batches++;
                LastAckAt = Timestamp.Now();
                LastError = null;
                Changed?.Invoke();

                if (!batch.More) {
                    break;
                }
            }
        }
    }

    private async Task<LogAck?> PostAsync(LogBatch batch, CancellationToken ct) {
        var body = batch.Body();

        if (body.Length > Logs.MaxBatch) {
            // should not happen at 2 MiB raw; shrink and let the next pass split it
            BatchRawBytes = Math.Max(64 * 1024, BatchRawBytes / 2);
            throw new HttpRequestException($"a batch of {batch.Lines.Count} lines packed to {body.Length} bytes; batches now {BatchRawBytes} bytes raw");
        }

        var to = url;
        using var request = new HttpRequestMessage(HttpMethod.Post, to) { Content = new ByteArrayContent(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
        request.Content.Headers.ContentEncoding.Add("gzip");
        using var response = await Stall.SendAsync(http, request, StallTimeout, ct).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge) {
            BatchRawBytes = Math.Max(64 * 1024, BatchRawBytes / 2);
            throw new HttpRequestException($"the service refused a batch as too large; batches now {BatchRawBytes} bytes raw");
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.ServiceUnavailable) {
            var wait = response.Headers.RetryAfter?.Delta ?? backoff;
            Fail($"logs: the service asked to wait {wait.TotalSeconds:0}s", wait);
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden) {
            // the token is wrong for this site: not something a retry fixes soon
            Fail("logs: the agent token was refused; lines keep until it is right", RetryMax);
            return null;
        }

        if (!response.IsSuccessStatusCode) {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"POST {to.AbsolutePath}: {(int)response.StatusCode} {Trim(text)}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var ack = await JsonSerializer.DeserializeAsync<LogAck>(stream, ProtocolJson.Options, ct).ConfigureAwait(false) ?? throw new HttpRequestException("empty ack");
        var hadFloor = spool.ServiceFloor;
        spool.SetServiceFloor(ack.Floor, ack.FloorUntil);

        if (ack.Floor != null && hadFloor == null) {
            Log?.Invoke(LogLevel.Warn, $"logs: the service keeps only {ack.Floor.Value.ToString().ToLowerInvariant()} and above for now (its budget for the day is spent)");
        }

        if (ack.RetryAfterS is { } r && r > 0) {
            retryAt = Timestamp.Now() + r;
        }

        return ack;
    }

    private void Fail(string message, TimeSpan wait) {
        retryAt = Timestamp.Now() + wait.TotalSeconds;
        backoff = TimeSpan.FromTicks(Math.Min(RetryMax.Ticks, backoff.Ticks * 2));

        if (LastError != message) {
            LastError = message;
            Log?.Invoke(LogLevel.Warn, message);
        }

        Changed?.Invoke();
    }

    private static string Describe(Exception e) => e is OperationCanceledException ? "the post timed out" : e.GetBaseException().Message;

    private static string Trim(string text) => text.Length > 200 ? text[..200] + "…" : text;
}

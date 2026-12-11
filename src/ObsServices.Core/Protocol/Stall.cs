using System.Net;

namespace ObsServices.Core.Protocol;

/// <summary>
/// An HTTP request <b>given up when it makes no progress</b> for a while, not after a total (v14: telemetry's record and the log lines,
/// 20 s): a large file on a slow link takes as long as it takes, but one still on its way to a node that is gone (its socket open,
/// nothing moving) is let go and sent again, to the node the agent is at by then.
/// </summary>
internal static class Stall {
    /// <summary>
    /// Send <paramref name="request"/>, its body watched as it goes, the answer read whole; <see cref="HttpRequestException"/> when no
    /// byte has moved for <paramref name="stall"/>. The client's own timeout should be infinite.
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, TimeSpan stall, CancellationToken ct) {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        guard.CancelAfter(stall);

        if (request.Content is { } content) {
            request.Content = new Watched(content, () => {
                try {
                    guard.CancelAfter(stall);
                } catch (ObjectDisposedException) {
                }
            });
        }

        try {
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, guard.Token).ConfigureAwait(false);
        } catch (OperationCanceledException e) when (!ct.IsCancellationRequested) {
            throw new HttpRequestException($"no progress for {stall.TotalSeconds:0}s", e);
        }
    }

    /// <summary>A body passed on as it is, telling of each piece written.</summary>
    private sealed class Watched : HttpContent {
        private readonly HttpContent inner;
        private readonly Action moved;

        public Watched(HttpContent inner, Action moved) {
            this.inner = inner;
            this.moved = moved;

            foreach (var (name, values) in inner.Headers) {
                if (!string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)) {
                    Headers.TryAddWithoutValidation(name, values);
                }
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) {
            await using var source = await inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            int n;

            while ((n = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0) {
                await stream.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                moved();
            }
        }

        protected override bool TryComputeLength(out long length) {
            if (inner.Headers.ContentLength is { } known) {
                length = known;
                return true;
            }

            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

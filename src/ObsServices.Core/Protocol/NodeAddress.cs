using System.Net;

namespace ObsServices.Core.Protocol;

/// <summary>
/// <b>An agent reaches any of several nodes</b> (protocol v14; the service's <c>docs/concepts/no-primary.md</c>, section A, and
/// <c>node_address</c>, <c>accepted_address</c> in <c>observatory/agent.py</c>). An agent is configured with one address or more;
/// <c>welcome</c> gives it the addresses for the site, in order, and a node that is not to serve it says <c>go_to</c>. An address is an
/// origin (<c>https://host[:port]</c>), and the agent takes one from the service only when its host is one it was configured with, or
/// under one: a list can send it nowhere else.
/// </summary>
public static class NodeAddress {
    /// <summary>The service says something at least this often (<c>beat</c> when it has nothing else).</summary>
    public const int BeatMs = 1000;

    /// <summary>This long with nothing from the service is a dead connection, whatever the socket says.</summary>
    public const int SilenceMs = 4000;

    /// <summary>The oldest agent the service takes.</summary>
    public const int MinAgentProtocol = 14;

    /// <summary>
    /// An address as an origin (<c>scheme://host[:port]</c>, lower case, no trailing slash); null for anything else: another scheme
    /// than http(s), a path, a query, a fragment, credentials, no host or a port that is no number.
    /// </summary>
    public static string? Origin(string? address) {
        var text = (address ?? string.Empty).Trim();

        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) {
            return null;
        }

        // (Uri says "/" for no path at all; a trailing "?" or "#" with nothing after it is still one)
        if (string.IsNullOrEmpty(u.Host) || u.UserInfo.Length > 0 || u.AbsolutePath != "/" || u.Query.Length > 0 || u.Fragment.Length > 0 || text.Contains('?') || text.Contains('#') || text.Contains('@')) {
            return null;
        }

        return $"{u.Scheme}://{u.Authority}".ToLowerInvariant();
    }

    /// <summary>
    /// Whether an agent configured with <paramref name="given"/> takes <paramref name="address"/> from the service: its host is the
    /// host of one of them, or under it (a name has hosts under it; an IP address has none), and it is <c>http</c> only where that one
    /// is. The port is not compared.
    /// </summary>
    public static bool Accepted(string? address, IEnumerable<string> given) {
        if (Origin(address) is not { } a) {
            return false;
        }

        var au = new Uri(a);
        var host = Host(au);

        foreach (var g in given) {
            if (Origin(g) is not { } go) {
                continue;
            }

            var gu = new Uri(go);
            var gh = Host(gu);

            if (gh.Length == 0 || (au.Scheme == Uri.UriSchemeHttp && gu.Scheme != Uri.UriSchemeHttp)) {
                continue;
            }

            if (host == gh || (!IsIp(gu) && host.EndsWith("." + gh, StringComparison.Ordinal))) {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The addresses an agent is configured with, from one setting: separated by commas, semicolons or white space, each made an
    /// origin, the first of each kept. Throws <see cref="ArgumentException"/> naming the first that is not an origin, or when there are
    /// none.
    /// </summary>
    public static List<string> Parse(string? setting) {
        var out_ = new List<string>();

        foreach (var part in (setting ?? string.Empty).Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
            var a = Origin(part) ?? throw new ArgumentException($"`{part}` is not an address the agent can reach the service at: give an origin, such as https://observatory.services (no path)");

            if (!out_.Contains(a)) {
                out_.Add(a);
            }
        }

        return out_.Count > 0 ? out_ : throw new ArgumentException("no address to reach the service at");
    }

    /// <summary>The address of the agent socket at <paramref name="origin"/> for <paramref name="siteId"/>.</summary>
    public static Uri AgentSocket(string origin, string siteId) {
        var o = origin.TrimEnd('/');
        var ws = o.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" + o[8..] : o.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "ws://" + o[7..] : o;
        return new Uri($"{ws}/ws/agent/{siteId}");
    }

    private static string Host(Uri u) => (u.HostNameType == UriHostNameType.IPv6 ? u.Host.Trim('[', ']') : u.IdnHost).ToLowerInvariant();

    private static bool IsIp(Uri u) => u.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || IPAddress.TryParse(u.Host.Trim('[', ']'), out _);
}

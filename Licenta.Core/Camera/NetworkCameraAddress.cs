using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Licenta.Core.Camera;

/// <summary>
/// The address of a network camera, accepted only in the form <c>rtsp://host[:port][/path][?query]</c>
/// (or <c>rtsps://</c>). The video library opens files, devices and many other protocols with the
/// same call, so nothing reaches it that did not pass through here. An address never carries a
/// user name or a password: those are separate fields, added only when the stream is opened.
/// </summary>
public sealed class NetworkCameraAddress : IEquatable<NetworkCameraAddress>
{
    /// <summary>Longest address accepted, in characters.</summary>
    public const int MaxLength = 512;

    public const int MaxUserNameLength = 64;

    public const int MaxPasswordLength = 128;

    private const int DefaultRtspPort = 554;
    private const int DefaultRtspsPort = 322;

    private NetworkCameraAddress(string scheme, string host, int port, string pathAndQuery)
    {
        Scheme = scheme;
        Host = host;
        Port = port;
        PathAndQuery = pathAndQuery;
        Text = $"{scheme}://{host}:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}{pathAndQuery}";
    }

    /// <summary><c>rtsp</c> or <c>rtsps</c>, in lower case.</summary>
    public string Scheme { get; }

    /// <summary>The host as it goes into a URL: a DNS name in lower case, an IPv4 address, or an IPv6 address in brackets.</summary>
    public string Host { get; }

    public int Port { get; }

    /// <summary>Starts with '/'; escaped, ASCII only.</summary>
    public string PathAndQuery { get; }

    /// <summary>The whole address in its canonical form, without credentials. Safe to show and to store.</summary>
    public string Text { get; }

    /// <summary>
    /// Accepts the address or says no; never throws. Refused: another scheme, a user name or a
    /// password inside the address, a fragment, no host, a port outside 1..65535, anything longer
    /// than <see cref="MaxLength"/>, and control or space characters anywhere.
    /// </summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out NetworkCameraAddress? address)
    {
        address = null;
        if (text is null)
        {
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.Length is 0 or > MaxLength || HasForbiddenCharacter(trimmed))
        {
            return false;
        }

        // The scheme is compared on the text itself: Uri would also accept "RTSP:host" forms that
        // are not what was typed, and a relative text must never be completed into something else.
        string scheme;
        if (trimmed.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "rtsp";
        }
        else if (trimmed.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = "rtsps";
        }
        else
        {
            return false;
        }

        // '@' before the first '/' of the rest is a user part, whatever Uri makes of it.
        var rest = trimmed.AsSpan(scheme.Length + 3);
        var authorityEnd = rest.IndexOfAny('/', '?', '#');
        var authority = authorityEnd < 0 ? rest : rest[..authorityEnd];
        if (authority.IsEmpty || authority.Contains('@') || authority.Contains('%'))
        {
            // '%' in a host is an escaped character or the zone of a link-local IPv6 address;
            // neither would be kept as it was typed.
            return false;
        }

        // "." and ".." segments would be resolved away, so the camera would be asked for a path
        // other than the one shown here.
        var afterAuthority = authorityEnd < 0 ? [] : rest[authorityEnd..];
        var pathEnd = afterAuthority.IndexOfAny('?', '#');
        if (HasDotSegment(pathEnd < 0 ? afterAuthority : afterAuthority[..pathEnd]))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, scheme, StringComparison.Ordinal)
            || uri.UserInfo.Length != 0
            || uri.Fragment.Length != 0
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            return false;
        }

        var host = uri.HostNameType == UriHostNameType.IPv6
            ? uri.Host
            : uri.IdnHost.ToLowerInvariant();
        if (host.Length == 0 || HasForbiddenCharacter(host))
        {
            return false;
        }

        // Uri does not know the scheme: only a port that was not written counts as "default".
        var port = !uri.IsDefaultPort ? uri.Port : scheme == "rtsp" ? DefaultRtspPort : DefaultRtspsPort;
        if (port is < 1 or > 65535)
        {
            return false;
        }

        var pathAndQuery = uri.GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped);
        if (pathAndQuery.Length == 0)
        {
            pathAndQuery = "/";
        }

        if (pathAndQuery[0] != '/' || !IsPlainAscii(pathAndQuery))
        {
            return false;
        }

        var parsed = new NetworkCameraAddress(scheme, host, port, pathAndQuery);
        if (parsed.Text.Length > MaxLength)
        {
            return false;
        }

        address = parsed;
        return true;
    }

    /// <summary>
    /// True when the pair can be used: both absent, a user name alone, or both. A password without
    /// a user name, control characters and anything over the length limits are refused.
    /// </summary>
    public static bool AreValidCredentials(string? userName, string? password)
    {
        var hasUser = !string.IsNullOrEmpty(userName);
        var hasPassword = !string.IsNullOrEmpty(password);
        if (!hasUser)
        {
            return !hasPassword;
        }

        return userName!.Length <= MaxUserNameLength
            && !HasControlCharacter(userName)
            && !userName.AsSpan().ContainsAny(' ', '\t')
            && (!hasPassword || (password!.Length <= MaxPasswordLength && !HasControlCharacter(password)));
    }

    /// <summary>
    /// The address as the video library needs it, with the credentials in it. Holds a secret:
    /// it is built right before the stream is opened and is never stored, shown or logged.
    /// </summary>
    public string ToConnectionAddress(string? userName, string? password)
    {
        if (!AreValidCredentials(userName, password))
        {
            throw new ArgumentException("The credentials of the camera are not valid.", nameof(userName));
        }

        if (string.IsNullOrEmpty(userName))
        {
            return Text;
        }

        var port = Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var user = Uri.EscapeDataString(userName);
        return string.IsNullOrEmpty(password)
            ? $"{Scheme}://{user}@{Host}:{port}{PathAndQuery}"
            : $"{Scheme}://{user}:{Uri.EscapeDataString(password)}@{Host}:{port}{PathAndQuery}";
    }

    /// <summary>True when both addresses name the same host and port: stored credentials belong to that pair.</summary>
    public bool HasSameEndpoint(NetworkCameraAddress other) =>
        other is not null
        && string.Equals(Scheme, other.Scheme, StringComparison.Ordinal)
        && string.Equals(Host, other.Host, StringComparison.Ordinal)
        && Port == other.Port;

    public bool Equals(NetworkCameraAddress? other) => other is not null && string.Equals(Text, other.Text, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as NetworkCameraAddress);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Text);

    public override string ToString() => Text;

    private static bool HasForbiddenCharacter(string text)
    {
        foreach (var c in text)
        {
            // Format characters (zero-width spaces and joiners, direction marks) cannot be seen
            // and would be dropped silently from a host name.
            if (char.IsControl(c)
                || char.IsWhiteSpace(c)
                || char.GetUnicodeCategory(c) == UnicodeCategory.Format
                || c is '\\' or '"' or '<' or '>' or '^' or '`' or '{' or '|' or '}')
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasDotSegment(ReadOnlySpan<char> path)
    {
        foreach (var range in path.Split('/'))
        {
            var segment = path[range];
            if (segment.Contains('.') || segment.Contains('%'))
            {
                var plain = Uri.UnescapeDataString(segment.ToString());
                if (plain is "." or "..")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasControlCharacter(string text)
    {
        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPlainAscii(string text)
    {
        foreach (var c in text)
        {
            if (c is <= ' ' or > '~')
            {
                return false;
            }
        }

        return true;
    }
}

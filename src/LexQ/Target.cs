using System.Globalization;

namespace LexQ;

/// <summary>Where the calls of a client go.</summary>
internal sealed class Target
{
    // The base URL without a slash at its end.
    private readonly string _base;

    /// <summary>Whether the base URL is plain http, which is accepted only for this machine.</summary>
    internal bool IsPlainHttp { get; }

    /// <summary>Checks a base URL. The errors never quote it, because it could hold a password.</summary>
    /// <exception cref="ArgumentException">The client cannot use the base URL.</exception>
    internal Target(string baseUrl, string parameter)
    {
        ArgumentException Refused(string problem) => new($"{nameof(LexqClientOptions.BaseUrl)} {problem}", parameter);
        const string NotAbsolute = "must be an absolute URL, such as " + Contract.DefaultBaseUrl;

        if (baseUrl is null || baseUrl.AsSpan().ContainsAnyExceptInRange('!', '~'))
        {
            throw Refused(NotAbsolute);
        }
        if (baseUrl.AsSpan().ContainsAny('?', '#'))
        {
            throw Refused("must not have a query or a fragment");
        }
        // Uri would read a text such as //api.lexq.io as the name of a file on another machine.
        int start = baseUrl.IndexOf("://", StringComparison.Ordinal) + 3;
        if (start < 3)
        {
            throw Refused(NotAbsolute);
        }
        int end = baseUrl.IndexOf('/', start);
        string authority = baseUrl[start..(end < 0 ? baseUrl.Length : end)];
        if (authority.Contains('@', StringComparison.Ordinal))
        {
            throw Refused($"must not carry credentials. Pass the API key to {nameof(LexqClient)}");
        }
        string port = authority[(authority.LastIndexOf(':') + 1)..];
        if (authority.EndsWith(":" + port, StringComparison.Ordinal) && port.Length > 0 && port.All(char.IsAsciiDigit)
            && !(ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out ushort number) && number > 0))
        {
            throw Refused("must have a port from 1 to 65535");
        }
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? url)
            || url.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            throw Refused(NotAbsolute);
        }
        IsPlainHttp = url.Scheme == Uri.UriSchemeHttp;
        if (url.Scheme != Uri.UriSchemeHttps && !(IsPlainHttp && url.Host is "localhost" or "127.0.0.1" or "[::1]"))
        {
            throw Refused("must use https. Plain http is accepted only for localhost, 127.0.0.1, and [::1]");
        }
        _base = $"{url.Scheme}://{url.Authority}{url.AbsolutePath.TrimEnd('/')}";
    }

    /// <summary>Returns the URL that runs a policy group, with the group ID as one path segment.</summary>
    /// <exception cref="ArgumentException">A URL cannot carry the group ID.</exception>
    internal Uri ForGroup(string groupId)
    {
        ArgumentNullException.ThrowIfNull(groupId);
        if (groupId.Length == 0)
        {
            throw new ArgumentException("The group ID is empty", nameof(groupId));
        }
        if (groupId is "." or "..")
        {
            throw new ArgumentException($"The group ID cannot be \"{groupId}\": in a URL it moves the request to another path", nameof(groupId));
        }
        for (int at = 0; at < groupId.Length; at++)
        {
            if (char.IsSurrogatePair(groupId, at))
            {
                at++;
            }
            else if (char.IsSurrogate(groupId[at]))
            {
                throw new ArgumentException("The group ID holds an unpaired surrogate, which a URL cannot carry", nameof(groupId));
            }
        }
        // Without this option, .NET 11 drops the escaped spaces at the end of a group ID that also has a
        // character outside ASCII.
        return new Uri($"{_base}/api/v1/execution/groups/{Uri.EscapeDataString(groupId)}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
    }
}

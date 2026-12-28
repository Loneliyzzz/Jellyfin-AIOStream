using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// The network a viewer is on, so the page can keep one quality for home and one for elsewhere. Only that depends on
/// it: bitrate limits and access follow Jellyfin's own idea of who is local.
/// </summary>
/// <param name="Place">"home" (this server's network), "away", or "unknown" behind a proxy that doesn't say who it's for.</param>
/// <param name="Id">Tells networks away from the server apart, so a viewer can say that one of them is their home. Not an address.</param>
public sealed record ViewerNetwork(string Place, string? Id = null)
{
    /// <summary>
    /// Many servers sit behind a reverse proxy or tunnel Jellyfin hasn't been told about (its "Known proxies"): every
    /// viewer then seems to be on the server itself. So a proxy's word is taken here, though only from a local one.
    /// </summary>
    /// <param name="cloudflare">CF-Connecting-IP.</param>
    /// <param name="forwarded">X-Forwarded-For: the viewer, then the proxies in between.</param>
    /// <param name="real">X-Real-IP.</param>
    /// <param name="salt">Makes the ID this server's own.</param>
    public static ViewerNetwork Of(IPAddress? direct, string? cloudflare, string? forwarded, string? real, Func<IPAddress, bool> isLocal, string salt)
    {
        if (direct == null)
        {
            return new ViewerNetwork("unknown");
        }

        IPAddress address = Plain(direct);
        if (isLocal(address))
        {
            IPAddress? viewer = Parse(cloudflare) ?? Parse(forwarded?.Split(',')[0]) ?? Parse(real);
            if (viewer == null)
            {
                return new ViewerNetwork(IPAddress.IsLoopback(address) ? "unknown" : "home");
            }

            address = viewer;
        }

        return isLocal(address) ? new ViewerNetwork("home") : new ViewerNetwork("away", IdOf(address, salt));
    }

    private static string IdOf(IPAddress address, string salt)
    {
        // A home has one IPv4 address, but a /64 of IPv6 ones that its devices pick from.
        byte[] bytes = address.GetAddressBytes();
        byte[] network = address.AddressFamily == AddressFamily.InterNetworkV6 ? bytes[..8] : bytes;
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(salt), network))[..16].ToLowerInvariant();
    }

    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>An address, perhaps with a port ("1.2.3.4:5", "[2001:db8::1]:5").</summary>
    private static IPAddress? Parse(string? text)
    {
        text = text?.Trim();
        return string.IsNullOrEmpty(text) ? null
            : IPAddress.TryParse(text, out IPAddress? address) ? Plain(address)
            : IPEndPoint.TryParse(text, out IPEndPoint? end) ? Plain(end.Address)
            : null;
    }
}

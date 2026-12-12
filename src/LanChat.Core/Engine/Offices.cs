using System.Net;
using System.Net.Sockets;

namespace LanChat.Core.Engine;

/// <summary>
/// Which office a PC is in, judged by its LAN address: 10.155.x.x is one office and 10.163.x.x another
/// (one organisation, separate sites). 172.16–31.x.x is split the same way; other ranges such as 192.168.1.x by
/// their first three numbers, because every home or small-office router has its own.
/// </summary>
public static class Offices
{
    public static string? Key(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out var a) || a.AddressFamily != AddressFamily.InterNetwork) return null;
        var b = a.GetAddressBytes();
        if (b[0] is 0 or 127 || b[0] == 169 && b[1] == 254) return null;
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 ? $"{b[0]}.{b[1]}" : $"{b[0]}.{b[1]}.{b[2]}";
    }

    /// <summary>"10.155" → "10.155.x.x", "192.168.1" → "192.168.1.x".</summary>
    public static string Label(string key) => key + (key.Count(c => c == '.') == 1 ? ".x.x" : ".x");

    /// <summary>The address that best names this PC's office: a 10.x address first, then 172.16–31, then any other.</summary>
    public static string? Primary(IEnumerable<string> ips) =>
        ips.Where(i => Key(i) is not null)
           .OrderBy(i => i.StartsWith("10.") ? 0 : i.StartsWith("172.") ? 1 : 2).FirstOrDefault();
}

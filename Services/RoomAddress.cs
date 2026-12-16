using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;

namespace playroom.Services;

/// <summary>Room endpoints are either loopback or a specific private IPv4 interface.</summary>
internal static class RoomAddress
{
    public const int DefaultPort = 48392;
    public const string ThisComputer = "This computer only";

    public static string[] HostChoices()
    {
        var choices = new List<string> { ThisComputer };
        try
        {
            choices.AddRange(NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(u => u.Address).Where(IsLan)
                .Select(ip => ip.ToString()).Distinct().Order());
        }
        catch (NetworkInformationException)
        {
            // same-machine rooms still work without adapter information
        }

        return choices.ToArray();
    }

    public static bool IsLan(IPAddress ip) => ip.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _];

    public static IPEndPoint Parse(string input)
    {
        var parts = input.Trim().Split(':');
        var host = parts[0].Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : parts[0];
        if (parts.Length > 2 || !IPAddress.TryParse(host, out var address) || address.ToString() != host ||
            !address.Equals(IPAddress.Loopback) && !IsLan(address))
        {
            throw new InvalidDataException("Enter a private IPv4 address or localhost, optionally followed by :port.");
        }

        return new IPEndPoint(address, parts.Length == 1 ? DefaultPort : ParsePort(parts[1]));
    }

    public static int ParsePort(string input) =>
        ushort.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port > 0
            ? port : throw new InvalidDataException("Enter a port between 1 and 65535.");
}

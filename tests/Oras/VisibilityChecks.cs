using System;
using System.IO;
using pk3DS.Core.Oras;

internal static class VisibilityChecks
{
    public static void Run()
    {
        // Two packed tracks for frames 0 through 8, with two bytes of name padding.
        byte[] section =
        [
            2,0,0,0, 12,0,0,0,
            4,66,111,100,121, 4,84,117,98,101, 0,0,
            0xFF,0x00, 0x04,0x01,
        ];
        var tracks = OrasVisibility.Decode(section, 8);
        if (tracks.IsVisible("Body", 7.75f) != true || tracks.IsVisible("Body", 8) != false ||
            tracks.IsVisible("Tube", 1.99f) != false || tracks.IsVisible("Tube", 2) != true ||
            tracks.IsVisible("Tube", 8) != true || tracks.IsVisible("Unknown", 2) != null)
            throw new Exception("Incorrect mesh visibility at a frame boundary.");

        Reject(section[..^1]);
        section[8] = 12;
        Reject(section);
        section[3] = 0x7F;
        Reject(section);
    }

    private static void Reject(byte[] data)
    {
        try { OrasVisibility.Decode(data, 8); }
        catch (InvalidDataException) { return; }
        throw new Exception("Invalid mesh visibility accepted.");
    }
}

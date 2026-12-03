namespace GameHub;

internal sealed record ConsolePlatformDetails(string Icon, string Image, string? EmulatorKey,
    string Version, string Website, string Notes);

internal static class ConsolePlatforms
{
    public static IReadOnlyList<string> Presets { get; } =
    [
        "3DO", "Action Max", "Amiga CD32", "Amiga CDTV", "Amstrad GX4000", "APF Imagination Machine", "APF MP1000",
        "Apple Pippin", "Arcadia 2001", "Atari 2600", "Atari 5200", "Atari 7800", "Atari Jaguar", "Atari Jaguar CD",
        "Atari Lynx", "Atari VCS (2021)", "Bally Astrocade", "Bandai Playdia", "Bandai Super Vision 8000",
        "Casio Loopy", "Casio PV-1000", "Coleco Telstar", "ColecoVision", "Commodore 64 Games System",
        "Dendy", "Dingoo A320", "Entex Adventure Vision", "Epoch Cassette Vision", "Epoch Super Cassette Vision",
        "Evercade", "Fairchild Channel F", "Famicom Disk System", "FM Towns Marty", "Game & Watch", "Game Boy",
        "Game Boy Advance", "Game Boy Color", "Game.com", "Gamate", "GamePark GP32", "GCE Vectrex", "Gizmondo",
        "Hartung Game Master", "Intellivision", "Interton VC 4000", "LeapFrog Leapster", "LeapFrog LeapTV",
        "Magnavox Odyssey", "Magnavox Odyssey²", "Mattel HyperScan", "Mega Duck", "Microvision",
        "Neo Geo AES", "Neo Geo CD", "Neo Geo Pocket", "Neo Geo Pocket Color",
        "Nintendo 3DS", "Nintendo 64", "Nintendo 64DD", "Nintendo DS", "Nintendo DSi", "Nintendo Entertainment System",
        "Nintendo GameCube", "Pokémon Mini", "Nintendo Switch", "Nokia N-Gage", "Nuon", "Ouya",
        "PC Engine / TurboGrafx-16", "PC Engine CD / TurboGrafx-CD", "PC Engine SuperGrafx", "PC-FX", "Philips CD-i",
        "PlayStation", "PlayStation 2", "PlayStation 3", "PlayStation 4", "PlayStation 5", "PlayStation Portable",
        "PlayStation Vita", "RCA Studio II", "R-Zone", "Sega 32X", "Sega CD / Mega-CD", "Sega Dreamcast",
        "Sega Game Gear", "Sega Master System", "Sega Mega Drive / Genesis", "Sega Pico", "Sega Saturn", "Sega SG-1000",
        "Sega Advanced Pico Beena", "Sharp Twin Famicom", "Super Nintendo", "Switch 2", "Tandy VIS",
        "Tapwave Zodiac", "TurboExpress", "UzeBox", "V.Smile", "Virtual Boy",
        "VTech CreatiVision", "Watara Supervision", "Wii", "Wii U", "WonderSwan", "WonderSwan Color",
        "Xbox", "Xbox 360", "Xbox One", "Xbox Series X|S", "Zeebo"
    ];

    public static string Normalize(string platform)
    {
        var name = platform.Trim();
        if (name.Equals("Switch", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Nintendo Switch", StringComparison.OrdinalIgnoreCase))
            return "Nintendo Switch";
        if (name.Equals("Switch 2", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Nintendo Switch 2", StringComparison.OrdinalIgnoreCase))
            return "Switch 2";
        return name;
    }
}
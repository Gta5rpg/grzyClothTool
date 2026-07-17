using System;

namespace grzyClothTool.Constants;

public static class GlobalConstants
{
    public const int MAX_DRAWABLES_IN_ADDON_LIMIT = 256; // drawable index is a byte (0-255), hard cap for one ymt

    public const int MAX_DRAWABLES_IN_ADDON = MAX_DRAWABLES_IN_ADDON_LIMIT; // sp/ragemp/altv support 256 per category in one ymt

    public const int MAX_DRAWABLES_IN_ADDON_FIVEM = 128; // fivem engine limit is 128 per category, addons are split into chunks of 128 at build time
    public const int MAX_DRAWABLE_TEXTURES = 26;
    public const string ASSETS_FOLDER_NAME = "project_assets";
    public static readonly Uri DISCORD_INVITE_URL = new("https://discord.gg/HCQutNhxWt");
    public static readonly string GRZY_TOOLS_URL = "https://grzy.tools";
}

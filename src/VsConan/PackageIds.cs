using System;

namespace VsConan;

/// <summary>Must match the symbols in VsConanPackage.vsct.</summary>
internal static class PackageGuids
{
    public const string PackageString = "b0936d89-2ca9-4bff-b436-e9b263f971a2";
    public const string CommandSetString = "7567d0e1-08e2-4f9e-b037-d72b4de5e320";

    public static readonly Guid CommandSet = new(CommandSetString);
}

internal static class PackageIds
{
    public const int InstallDependenciesCommand = 0x0100;
    public const int SelectProfilesCommand = 0x0101;
    public const int ShowStatusCommand = 0x0102;
    public const int BuildWorkspaceCommand = 0x0103;
    public const int LogInCommand = 0x0104;

    public const int ExplorerShowCommand = 0x0200;
    public const int ExplorerRefresh = 0x0201;
    public const int ExplorerRemove = 0x0202;
    public const int ExplorerOpenFolder = 0x0203;
    public const int ExplorerCopyReference = 0x0204;
    public const int ExplorerCopyPath = 0x0205;
    public const int ExplorerOpenProfile = 0x0206;
    public const int ExplorerLogIn = 0x0207;
    public const int ExplorerLogOut = 0x0208;
    public const int ExplorerCleanCache = 0x0209;
    public const int ExplorerRemoveUnused = 0x020A;
    public const int ExplorerToolbar = 0x1100;
    public const int ExplorerContextMenu = 0x1110;
}

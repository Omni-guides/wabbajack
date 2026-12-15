using System;
using System.Collections.Generic;
using System.IO;
using Wabbajack.Paths;
using Wabbajack.Paths.IO;

namespace Wabbajack.Networking.Bethesda.Steam;

/// <summary>
///     Finds the Steamworks library that mints the ticket. On Windows that is the <c>steam_api64.dll</c> the
///     game ships in its own folder. A Proton install ships only the Windows DLL, which a native process
///     cannot load, so on Linux the native <c>libsteam_api.so</c> is looked for instead: the one that any
///     Steam game with a Linux build ships, or one the caller points at. It speaks to the same native Steam
///     client over the same pipe, so which game it came from does not matter.
/// </summary>
public static class SteamApiLibraryLocator
{
    public const string OverrideVariable = "WABBAJACK_STEAM_API_LIB";

    public const string WindowsLibraryName = "steam_api64.dll";

    public const string LinuxLibraryName = "libsteam_api.so";

    private const int MaxScanDepth = 4;

    public static string LibraryName => OperatingSystem.IsWindows() ? WindowsLibraryName : LinuxLibraryName;

    /// <summary>
    ///     The library to load for a game installed in <paramref name="gameFolder" />, or null. On Windows only
    ///     the game's own copy counts. On Linux the order is the override variable, the game's folder, the
    ///     folder Wabbajack runs from, then any 64-bit x86 copy found in the Steam libraries around the game.
    /// </summary>
    public static AbsolutePath? Locate(AbsolutePath gameFolder, string? overridePath = null)
    {
        if (OperatingSystem.IsWindows())
        {
            var windowsLibrary = gameFolder.Combine(WindowsLibraryName);
            return windowsLibrary.FileExists() ? windowsLibrary : null;
        }

        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return AbsolutePath.ConvertNoFailure(overridePath);

        var inGame = gameFolder.Combine(LinuxLibraryName);
        if (inGame.FileExists()) return inGame;

        var beside = Path.Combine(AppContext.BaseDirectory, LinuxLibraryName);
        if (File.Exists(beside)) return AbsolutePath.ConvertNoFailure(beside);

        foreach (var root in SteamCommonFolders(gameFolder))
        {
            var found = FindIn(root);
            if (found != null) return found;
        }

        return null;
    }

    private static IEnumerable<string> SteamCommonFolders(AbsolutePath gameFolder)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var parent = gameFolder.Parent;
        if (parent.FileName.ToString() != "common") yield break;
        if (seen.Add(parent.ToString())) yield return parent.ToString();

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var relative in new[]
                 {
                     ".local/share/Steam/steamapps/common",
                     ".steam/steam/steamapps/common",
                     ".var/app/com.valvesoftware.Steam/.local/share/Steam/steamapps/common"
                 })
        {
            var candidate = Path.Combine(home, relative);
            if (Directory.Exists(candidate) && seen.Add(candidate)) yield return candidate;
        }
    }

    private static AbsolutePath? FindIn(string commonFolder)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = MaxScanDepth,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        IEnumerable<string> games;
        try
        {
            games = Directory.EnumerateDirectories(commonFolder);
        }
        catch (Exception)
        {
            return null;
        }

        foreach (var game in games)
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(game, LinuxLibraryName, options);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var file in files)
                if (IsX64Elf(file))
                    return AbsolutePath.ConvertNoFailure(file);
        }

        return null;
    }

    /// <summary>
    ///     A scanned file is only a candidate if it can be loaded here: an ELF object, 64-bit, for x86-64.
    ///     Games ship arm64 and 32-bit builds beside the one wanted, and loading the wrong one fails with an
    ///     error that says nothing about why.
    /// </summary>
    public static bool IsX64Elf(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var header = new byte[20];
            if (stream.Read(header, 0, header.Length) < header.Length) return false;
            return header[0] == 0x7F && header[1] == (byte) 'E' && header[2] == (byte) 'L' &&
                   header[3] == (byte) 'F' && header[4] == 2 && header[18] == 0x3E && header[19] == 0x00;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

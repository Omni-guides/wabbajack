using System;
using System.IO;
using Wabbajack.Networking.Bethesda.Steam;
using Wabbajack.Paths;
using Xunit;

namespace Wabbajack.Networking.Bethesda.Test;

public class SteamApiLibraryLocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wj-steamlib-" + Guid.NewGuid().ToString("N"));

    public SteamApiLibraryLocatorTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
    }

    private string Write(string relative, byte[] bytes)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Elf(byte elfClass, byte machine)
    {
        var header = new byte[64];
        header[0] = 0x7F;
        header[1] = (byte) 'E';
        header[2] = (byte) 'L';
        header[3] = (byte) 'F';
        header[4] = elfClass;
        header[18] = machine;
        return header;
    }

    [Fact]
    public void AnX64ElfIsRecognised()
    {
        Assert.True(SteamApiLibraryLocator.IsX64Elf(Write("a/lib.so", Elf(2, 0x3E))));
    }

    [Fact]
    public void AnArmOrThirtyTwoBitElfIsNot()
    {
        Assert.False(SteamApiLibraryLocator.IsX64Elf(Write("a/arm.so", Elf(2, 0xB7))));
        Assert.False(SteamApiLibraryLocator.IsX64Elf(Write("a/x86.so", Elf(1, 0x03))));
    }

    [Fact]
    public void ANonElfOrShortFileIsNot()
    {
        Assert.False(SteamApiLibraryLocator.IsX64Elf(Write("a/dll.so", new byte[64])));
        Assert.False(SteamApiLibraryLocator.IsX64Elf(Write("a/short.so", new byte[4])));
        Assert.False(SteamApiLibraryLocator.IsX64Elf(Path.Combine(_root, "missing.so")));
    }

    [Fact]
    public void TheOverrideWinsOnLinux()
    {
        if (OperatingSystem.IsWindows()) return;

        var overridden = Write("elsewhere/libsteam_api.so", Array.Empty<byte>());
        Write("Game/libsteam_api.so", Array.Empty<byte>());

        var found = SteamApiLibraryLocator.Locate(AbsolutePath.ConvertNoFailure(Path.Combine(_root, "Game")),
            overridden);

        Assert.Equal(overridden, found?.ToString());
    }

    [Fact]
    public void TheGameFolderCopyIsUsedBeforeAnyScan()
    {
        if (OperatingSystem.IsWindows()) return;

        var inGame = Write("steamapps/common/Game/libsteam_api.so", Array.Empty<byte>());
        Write("steamapps/common/Other/bin/libsteam_api.so", Elf(2, 0x3E));

        var found = SteamApiLibraryLocator.Locate(
            AbsolutePath.ConvertNoFailure(Path.Combine(_root, "steamapps/common/Game")));

        Assert.Equal(inGame, found?.ToString());
    }

    [Fact]
    public void AnotherGamesX64CopyIsFoundAndWrongArchitecturesAreSkipped()
    {
        if (OperatingSystem.IsWindows()) return;

        Write("steamapps/common/Game/Game.exe", Array.Empty<byte>());
        Write("steamapps/common/Arm/bin/arm64/libsteam_api.so", Elf(2, 0xB7));
        var good = Write("steamapps/common/Native/lib/libsteam_api.so", Elf(2, 0x3E));

        var found = SteamApiLibraryLocator.Locate(
            AbsolutePath.ConvertNoFailure(Path.Combine(_root, "steamapps/common/Game")));

        Assert.Equal(good, found?.ToString());
    }
}

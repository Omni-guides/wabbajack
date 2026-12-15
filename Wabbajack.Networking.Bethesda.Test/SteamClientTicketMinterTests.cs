using System;
using System.IO;
using Wabbajack.Networking.Bethesda.Steam;
using Xunit;

namespace Wabbajack.Networking.Bethesda.Test;

[Collection("SteamClientEnv")]
public class SteamClientTicketMinterTests : IDisposable
{
    private readonly string _previous = Environment.GetEnvironmentVariable(SteamClientTicketMinter.OverrideVariable) ?? "";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wj-steamclient-" + Guid.NewGuid().ToString("N"));

    public SteamClientTicketMinterTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SteamClientTicketMinter.OverrideVariable,
            _previous.Length == 0 ? null : _previous);
        Directory.Delete(_root, true);
    }

    [Fact]
    public void AnOverridePointingAtAFileIsUsed()
    {
        var file = Path.Combine(_root, "steamclient.so");
        File.WriteAllBytes(file, Array.Empty<byte>());
        Environment.SetEnvironmentVariable(SteamClientTicketMinter.OverrideVariable, file);

        Assert.Equal(file, SteamClientTicketMinter.Locate());
    }

    [Fact]
    public void AnOverridePointingAtNothingMeansNoClientRatherThanAGuess()
    {
        Environment.SetEnvironmentVariable(SteamClientTicketMinter.OverrideVariable,
            Path.Combine(_root, "missing.so"));

        Assert.Null(SteamClientTicketMinter.Locate());
    }
}

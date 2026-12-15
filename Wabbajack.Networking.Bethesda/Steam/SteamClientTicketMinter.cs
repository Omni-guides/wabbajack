using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Wabbajack.Networking.Bethesda.Steam;

/// <summary>
///     Mints the ticket on Linux by talking to the user's own <c>steamclient.so</c>, the library the Steam
///     client itself is built from, instead of loading a <c>libsteam_api.so</c> that a Proton game does not
///     ship and that Wabbajack may not redistribute. <c>libsteam_api.so</c> is only a thin wrapper over this
///     same sequence: create an <c>ISteamClient</c>, open a pipe, connect to the global user, ask it for the
///     <c>ISteamUser</c> and <c>ISteamUtils</c> interfaces, and call methods on them.
///     <para>
///         The interfaces are C++ objects, so each call is a function pointer read from the object's vtable.
///         The slot numbers are those of the pinned interface versions below; a version that is not served is
///         reported as <see cref="SteamAppTicketError.InterfaceUnavailable" /> so the caller can fall back to a
///         <c>libsteam_api.so</c> if there is one.
///     </para>
/// </summary>
public static class SteamClientTicketMinter
{
    public const string OverrideVariable = "WABBAJACK_STEAMCLIENT";

    private const string ClientVersion = "SteamClient023";
    private const string UserVersion = "SteamUser023";
    private const string UtilsVersion = "SteamUtils010";

    private const int ClientCreatePipe = 0;
    private const int ClientReleasePipe = 1;
    private const int ClientConnectToGlobalUser = 2;
    private const int ClientGetUser = 5;
    private const int ClientGetUtils = 9;
    private const int UserRequestTicket = 21;
    private const int UserGetTicket = 22;
    private const int UtilsIsCallCompleted = 11;
    private const int UtilsGetCallResult = 13;

    private static readonly byte[] TicketPayload = new byte[4];
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr CreateInterfaceFn([MarshalAs(UnmanagedType.LPStr)] string name, out int returnCode);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte BGetCallbackFn(int pipe, IntPtr message);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte FreeLastCallbackFn(int pipe);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PipeFn(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ConnectFn(IntPtr self, int pipe);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetUserFn(IntPtr self, int user, int pipe,
        [MarshalAs(UnmanagedType.LPStr)] string version);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetUtilsFn(IntPtr self, int pipe, [MarshalAs(UnmanagedType.LPStr)] string version);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte ReleasePipeFn(IntPtr self, int pipe);

    public static string? Locate()
    {
        var overridden = Environment.GetEnvironmentVariable(OverrideVariable);
        if (!string.IsNullOrWhiteSpace(overridden)) return File.Exists(overridden) ? overridden : null;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var relative in new[]
                 {
                     ".local/share/Steam/linux64/steamclient.so",
                     ".steam/steam/linux64/steamclient.so",
                     ".var/app/com.valvesoftware.Steam/.local/share/Steam/linux64/steamclient.so"
                 })
        {
            var candidate = Path.Combine(home, relative);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    public static byte[] Mint(string steamClientPath, string gameName, TimeSpan timeout, ILogger logger,
        CancellationToken token)
    {
        IntPtr handle;
        try
        {
            handle = NativeLibrary.Load(steamClientPath);
        }
        catch (Exception ex)
        {
            throw new SteamAppTicketException(SteamAppTicketError.SteamApiMissing,
                $"{steamClientPath} could not be loaded: {ex.Message}", ex);
        }

        var client = IntPtr.Zero;
        var pipe = 0;
        try
        {
            var createInterface = Export<CreateInterfaceFn>(handle, "CreateInterface", gameName);
            var getCallback = Export<BGetCallbackFn>(handle, "Steam_BGetCallback", gameName);
            var freeCallback = Export<FreeLastCallbackFn>(handle, "Steam_FreeLastCallback", gameName);

            client = createInterface(ClientVersion, out _);
            if (client == IntPtr.Zero) throw Unavailable(gameName, $"{ClientVersion} is not served");

            pipe = Slot<PipeFn>(client, ClientCreatePipe)(client);
            if (pipe == 0)
                throw new SteamAppTicketException(SteamAppTicketError.InitFailed,
                    $"{SteamAppTicketError.InitFailed.DefaultMessage(gameName)} (Steam gave no pipe)");

            var steamUser = Slot<ConnectFn>(client, ClientConnectToGlobalUser)(client, pipe);
            if (steamUser == 0)
                throw new SteamAppTicketException(SteamAppTicketError.InitFailed,
                    $"{SteamAppTicketError.InitFailed.DefaultMessage(gameName)} (Steam would not connect a user)");

            var user = Slot<GetUserFn>(client, ClientGetUser)(client, steamUser, pipe, UserVersion);
            var utils = Slot<GetUtilsFn>(client, ClientGetUtils)(client, pipe, UtilsVersion);
            if (user == IntPtr.Zero) throw Unavailable(gameName, $"{UserVersion} is not served");
            if (utils == IntPtr.Zero) throw Unavailable(gameName, $"{UtilsVersion} is not served");

            logger.LogDebug("Connected to the Steam client through {Path}", steamClientPath);
            return Request(user, utils, pipe, getCallback, freeCallback, gameName, timeout, logger, token);
        }
        finally
        {
            if (client != IntPtr.Zero && pipe != 0)
                try
                {
                    Slot<ReleasePipeFn>(client, ClientReleasePipe)(client, pipe);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Releasing the Steam pipe threw");
                }

            NativeLibrary.Free(handle);
        }
    }

    private static byte[] Request(IntPtr user, IntPtr utils, int pipe, BGetCallbackFn getCallback,
        FreeLastCallbackFn freeCallback, string gameName, TimeSpan timeout, ILogger logger,
        CancellationToken token)
    {
        var request = Slot<RequestFn>(user, UserRequestTicket);
        var fetch = Slot<FetchFn>(user, UserGetTicket);
        var isCompleted = Slot<IsCompletedFn>(utils, UtilsIsCallCompleted);
        var getResult = Slot<GetResultFn>(utils, UtilsGetCallResult);

        var payload = Marshal.AllocHGlobal(TicketPayload.Length);
        var buffer = Marshal.AllocHGlobal(SteamApiNative.TicketBufferSize);
        var message = Marshal.AllocHGlobal(32);
        var response = Marshal.AllocHGlobal(SteamApiNative.EncryptedAppTicketResponseSize);
        try
        {
            Marshal.Copy(TicketPayload, 0, payload, TicketPayload.Length);
            var call = request(user, payload, TicketPayload.Length);
            logger.LogDebug("Asked Steam for an encrypted app ticket (call {Call})", call);

            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < timeout)
            {
                token.ThrowIfCancellationRequested();

                while (getCallback(pipe, message) != 0) freeCallback(pipe);

                if (fetch(user, buffer, SteamApiNative.TicketBufferSize, out var written) != 0 && written > 0)
                {
                    var ticket = new byte[written];
                    Marshal.Copy(buffer, ticket, 0, ticket.Length);
                    return ticket;
                }

                if (isCompleted(utils, call, out var pending) != 0 && pending == 0 &&
                    getResult(utils, call, response, SteamApiNative.EncryptedAppTicketResponseSize,
                        SteamApiNative.EncryptedAppTicketResponseCallback, out var failed) != 0 && failed == 0)
                {
                    var code = Marshal.ReadInt32(response);
                    if (code != SteamAppTicketMinter.SteamResultOk)
                        throw new SteamAppTicketException(SteamAppTicketError.TicketRefused,
                            $"Steam refused to issue an app ticket for {gameName}: " +
                            $"{SteamAppTicketMinter.DescribeResult(code)}.");
                }

                Thread.Sleep(PollInterval);
            }

            throw new SteamAppTicketException(SteamAppTicketError.TicketTimedOut,
                $"{SteamAppTicketError.TicketTimedOut.DefaultMessage(gameName)} " +
                $"(waited {timeout.TotalSeconds:0} seconds)");
        }
        finally
        {
            Marshal.FreeHGlobal(response);
            Marshal.FreeHGlobal(message);
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(payload);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong RequestFn(IntPtr self, IntPtr data, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte FetchFn(IntPtr self, IntPtr ticket, int max, out uint written);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IsCompletedFn(IntPtr self, ulong call, out byte failed);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte GetResultFn(IntPtr self, ulong call, IntPtr callback, int size, int expected,
        out byte failed);

    private static T Slot<T>(IntPtr obj, int index) where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(obj);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtable, index * IntPtr.Size));
    }

    private static T Export<T>(IntPtr library, string name, string gameName) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(library, name, out var address))
            throw Unavailable(gameName, $"{name} is not exported");
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static SteamAppTicketException Unavailable(string gameName, string detail)
    {
        return new SteamAppTicketException(SteamAppTicketError.InterfaceUnavailable,
            $"{SteamAppTicketError.InterfaceUnavailable.DefaultMessage(gameName)} ({detail})");
    }
}

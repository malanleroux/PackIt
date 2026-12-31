using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.Win32;
using PackIt.Core;

namespace PackIt.Menu;

/// <summary>The two functions through which Windows uses a DLL like this one.</summary>
internal static unsafe class Exports
{
    private const int StillNeeded = 1, NoSuchClass = unchecked((int)0x80040111);
    private static readonly StrategyBasedComWrappers Com = new();

    public static nint ThisDll
    {
        get
        {
            const uint fromAddress = 0x4, sameUseCount = 0x2;
            delegate* unmanaged<int> somethingInHere = &CanUnload;
            return Native.GetModuleHandleEx(fromAddress | sameUseCount, (nint)somethingInHere, out var dll) ? dll : 0;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "DllGetClassObject")]
    private static int GetClass(Guid* id, Guid* interfaceId, nint* result)
    {
        *result = 0;
        try
        {
            // PackIt.exe chooses the id, a new one for every version.
            var registration = ExplorerMenu.RegistrationOf(*id);
            return Registry.GetValue(registration, MenuEntry.ProgramValue, null) is null ? NoSuchClass : HandOut(new Factory(registration), interfaceId, result);
        }
        catch (Exception ex) { return ex.HResult; }
    }

    /// <summary>Compiled .NET code cannot be unloaded safely, so the answer is always no.</summary>
    [UnmanagedCallersOnly(EntryPoint = "DllCanUnloadNow")]
    private static int CanUnload() => StillNeeded;

    public static int HandOut(object target, Guid* interfaceId, nint* result)
    {
        var unknown = Com.GetOrCreateComInterfaceForObject(target, CreateComInterfaceFlags.None);
        try { return Marshal.QueryInterface(unknown, in *interfaceId, out *result); }
        finally { Marshal.Release(unknown); }
    }
}

[GeneratedComClass]
internal sealed unsafe partial class Factory(string registration) : IClassFactory
{
    public int CreateInstance(nint outer, Guid* interfaceId, nint* result)
    {
        const int noAggregation = unchecked((int)0x80040110);
        *result = 0;
        return outer != 0 ? noAggregation : Exports.HandOut(new ExplorerMenu(registration), interfaceId, result);
    }

    public void LockServer(int locked) { }
}

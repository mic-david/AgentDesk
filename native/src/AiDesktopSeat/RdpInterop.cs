using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace AiDesktopSeat;

[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IExtendedSettings
{
    void Put([MarshalAs(UnmanagedType.BStr)] string name, [In, MarshalAs(UnmanagedType.Struct)] ref object value);
    void Get([MarshalAs(UnmanagedType.BStr)] string name, [Out, MarshalAs(UnmanagedType.Struct)] out object value);
}

internal sealed class RdpAxHost : AxHost
{
    internal RdpAxHost(string clsid) : base(clsid) { }
    internal object Client => GetOcx();
}

internal sealed class RdpComHelper
{
    internal static readonly string[] CandidateClsids =
    [
        "{1DF7C823-B2D4-4B54-975A-F2AC5D7CF8B8}", // MsRdpClient11NotSafeForScripting (Win11 实测可用)
        "{A0C63C30-F08D-4AB4-907C-34905D770C7D}", // MsRdpClient10NotSafeForScripting
        "{8B918B82-7985-4C24-89DF-C33AD2BBFBCD}", // MsRdpClient9NotSafeForScripting
        "{A3BC03A0-041D-42E3-AD22-882B7865C9C5}"  // MsRdpClient8NotSafeForScripting
    ];

    private static readonly Guid EventsGuid = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
    private static readonly Guid NonScriptable5Guid = new("4F6996D5-D7B1-412C-B0FF-063718566907");
    private static readonly Guid IMsTscAxGuid = new("8C11EFAE-92C3-11D1-BC1E-00C04FA31489");

    private readonly ITypeLib library;

    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void LoadTypeLibEx(string file, int regKind, out ITypeLib typeLib);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutFlag(IntPtr self, short value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetFlag(IntPtr self, out short value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int VoidMethod(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UpdateDisplay(IntPtr self, uint width, uint height, uint physicalWidth,
        uint physicalHeight, uint orientation, uint desktopScale, uint deviceScale);

    private static readonly Guid DisplayInterface = new("28904001-04B6-436C-A55B-0AF1A0883DC9");

    internal static bool? ConfigureFrameBufferRedirection(object ocx, bool enable)
    {
        const string property = "EnableFrameBufferRedirection";
        if (ocx is not IExtendedSettings settings)
        {
            if (!enable) return null;
            throw new NotSupportedException($"The RDP control does not expose {property}.");
        }
        if (!enable)
        {
            // Older controls can omit this optional property. Keep their default for an ordinary connection.
            try
            {
                settings.Get(property, out object current);
                return current is bool observed ? observed : null;
            }
            catch (COMException) { return null; }
        }
        try
        {
            object value = enable;
            settings.Put(property, ref value);
            settings.Get(property, out object readBack);
            if (readBack is bool applied && applied == enable) return applied;
        }
        catch (COMException e)
        {
            throw new NotSupportedException($"The RDP control cannot apply {property}={enable} (HRESULT 0x{e.HResult:X8}).", e);
        }
        throw new NotSupportedException($"The RDP control did not confirm {property}={enable}.");
    }

    internal bool SupportsDisplayUpdate(object ocx)
    {
        Guid iid = DisplayInterface;
        IntPtr root = Marshal.GetIUnknownForObject(ocx), peer = IntPtr.Zero;
        try { return Marshal.QueryInterface(root, ref iid, out peer) == 0; }
        finally { if (peer != IntPtr.Zero) Marshal.Release(peer); Marshal.Release(root); }
    }

    internal void ValidateDisplayContract()
    {
        _ = GetDisplayUpdateOffset();
    }

    private int GetDisplayUpdateOffset()
    {
        Guid iid = DisplayInterface;
        library.GetTypeInfoOfGuid(ref iid, out var dual);
        dual.GetRefTypeOfImplType(-1, out int reference);
        dual.GetRefTypeInfo(reference, out var native);
        return GetVTableOffset(native, "UpdateSessionDisplaySettings", INVOKEKIND.INVOKE_FUNC, 7);
    }

    internal void UpdateDisplaySettings(object ocx, int width, int height)
    {
        Guid iid = DisplayInterface;
        int offset = GetDisplayUpdateOffset();
        IntPtr root = Marshal.GetIUnknownForObject(ocx), peer = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(root, ref iid, out peer));
            var update = Marshal.GetDelegateForFunctionPointer<UpdateDisplay>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(peer), offset));
            Marshal.ThrowExceptionForHR(update(peer, (uint)width, (uint)height, (uint)Math.Round(width * 25.4 / 96),
                (uint)Math.Round(height * 25.4 / 96), 0, 100, 100));
        }
        finally { if (peer != IntPtr.Zero) Marshal.Release(peer); Marshal.Release(root); }
    }

    internal RdpComHelper()
    {
        LoadTypeLibEx(Path.Combine(Environment.SystemDirectory, "mstscax.dll"), 2, out library);
    }

    internal void Subscribe(object ocx, string eventName, Delegate handler)
    {
        Guid eventId = EventsGuid;
        library.GetTypeInfoOfGuid(ref eventId, out var events);
        int[] ids = new int[1];
        events.GetIDsOfNames([eventName], 1, ids);
        ComEventsHelper.Combine(ocx, EventsGuid, ids[0], handler);
    }

    private static int GetVTableOffset(ITypeInfo info, string member, INVOKEKIND kind, int paramCount)
    {
        info.GetTypeAttr(out var attr);
        try
        {
            int count = Marshal.PtrToStructure<TYPEATTR>(attr).cFuncs;
            for (int i = 0; i < count; ++i)
            {
                info.GetFuncDesc(i, out var ptr);
                try
                {
                    var desc = Marshal.PtrToStructure<FUNCDESC>(ptr);
                    if (desc.invkind != kind || desc.cParams != paramCount) continue;
                    info.GetDocumentation(desc.memid, out string name, out _, out _, out _);
                    if (name == member && desc.oVft >= 3 * IntPtr.Size && desc.oVft % IntPtr.Size == 0)
                        return desc.oVft;
                }
                finally { info.ReleaseFuncDesc(ptr); }
            }
        }
        finally { info.ReleaseTypeAttr(attr); }
        throw new MissingMemberException($"{member} ({kind})");
    }

    internal void SetAllowPromptingForCredentials(object ocx, bool allow)
    {
        Guid iid = NonScriptable5Guid;
        library.GetTypeInfoOfGuid(ref iid, out var info);
        int putOffset = GetVTableOffset(info, "AllowPromptingForCredentials", INVOKEKIND.INVOKE_PROPERTYPUT, 1);
        var unknown = Marshal.GetIUnknownForObject(ocx);
        IntPtr instance = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, ref iid, out instance));
            var table = Marshal.ReadIntPtr(instance);
            var put = Marshal.GetDelegateForFunctionPointer<PutFlag>(Marshal.ReadIntPtr(table, putOffset));
            Marshal.ThrowExceptionForHR(put(instance, allow ? (short)-1 : (short)0));
        }
        finally
        {
            if (instance != IntPtr.Zero) Marshal.Release(instance);
            Marshal.Release(unknown);
        }
    }

    internal void SetCredentialMode(object ocx, bool enableCredSsp)
    {
        SetNonScriptable3Flag(ocx,"EnableCredSspSupport",enableCredSsp);
        SetNonScriptable3Flag(ocx,"PromptForCredentials",enableCredSsp);
    }

    internal void ValidateCredentialContract()
    {
        Guid iid=new("b3378d90-0728-45c7-8ed7-b6159fb92219");
        library.GetTypeInfoOfGuid(ref iid,out var info);
        foreach(string member in new[]{"EnableCredSspSupport","PromptForCredentials"}) {
            _=GetVTableOffset(info,member,INVOKEKIND.INVOKE_PROPERTYPUT,1);
            _=GetVTableOffset(info,member,INVOKEKIND.INVOKE_PROPERTYGET,1);
        }
    }

    private void SetNonScriptable3Flag(object ocx,string member,bool value)
    {
        Guid iid=new("b3378d90-0728-45c7-8ed7-b6159fb92219");
        library.GetTypeInfoOfGuid(ref iid,out var info);
        int offset=GetVTableOffset(info,member,INVOKEKIND.INVOKE_PROPERTYPUT,1);
        var unknown=Marshal.GetIUnknownForObject(ocx);IntPtr instance=IntPtr.Zero;
        try {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown,ref iid,out instance));
            var put=Marshal.GetDelegateForFunctionPointer<PutFlag>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance),offset));
            Marshal.ThrowExceptionForHR(put(instance,value?(short)-1:(short)0));
            int getOffset=GetVTableOffset(info,member,INVOKEKIND.INVOKE_PROPERTYGET,1);
            var get=Marshal.GetDelegateForFunctionPointer<GetFlag>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance),getOffset));
            Marshal.ThrowExceptionForHR(get(instance,out short observed));
            if((observed!=0)!=value)throw new InvalidOperationException(member+" did not read back.");
        } finally {if(instance!=IntPtr.Zero)Marshal.Release(instance);Marshal.Release(unknown);}
    }

    internal int Connect(object ocx) => InvokeIMsTscAxMethod(ocx, "Connect");
    internal int Disconnect(object ocx) => InvokeIMsTscAxMethod(ocx, "Disconnect");

    private int InvokeIMsTscAxMethod(object ocx, string methodName)
    {
        Guid iid = IMsTscAxGuid;
        library.GetTypeInfoOfGuid(ref iid, out var dual);
        dual.GetRefTypeOfImplType(-1, out int reference);
        dual.GetRefTypeInfo(reference, out var native);
        int offset = GetVTableOffset(native, methodName, INVOKEKIND.INVOKE_FUNC, 0);
        var unknown = Marshal.GetIUnknownForObject(ocx);
        IntPtr instance = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, ref iid, out instance));
            IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), offset);
            return Marshal.GetDelegateForFunctionPointer<VoidMethod>(fn)(instance);
        }
        finally
        {
            if (instance != IntPtr.Zero) Marshal.Release(instance);
            Marshal.Release(unknown);
        }
    }
}

namespace Runvoke.WinUI.Core;

internal sealed class AiCredentials : IAiCredentials
{
    private static string Target(string id) => "Runvoke/AI/" + Guid.ParseExact(id, "N").ToString("N");
    public void Write(string id, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var credential = new Credential { Type = 1, Target = Target(id), Size = (uint)bytes.Length, Blob = pin.AddrOfPinnedObject(), Persist = 2 };
            if (!CredWrite(ref credential, 0)) throw new AiException("无法保存到 Windows 凭据管理器，请检查密钥长度及账户权限。");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); pin.Free(); }
    }
    public string Read(string id)
    {
        if (!CredRead(Target(id), 1, 0, out var buffer)) throw new AiException("无法读取 API Key，请编辑服务并重新保存密钥。");
        try
        {
            var entry = Marshal.PtrToStructure<Credential>(buffer);
            return Marshal.PtrToStringUTF8(entry.Blob, checked((int)entry.Size)) ?? string.Empty;
        }
        finally { CredFree(buffer); }
    }
    public void Delete(string id) { if (id.Length > 0) CredDelete(Target(id), 1, 0); }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type; public string Target; public IntPtr Comment; public long LastWritten;
        public uint Size; public IntPtr Blob; public uint Persist, AttributeCount; public IntPtr Attributes, Alias, UserName;
    }
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode)] private static extern bool CredWrite(ref Credential value, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode)] private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode)] private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(IntPtr buffer);
}

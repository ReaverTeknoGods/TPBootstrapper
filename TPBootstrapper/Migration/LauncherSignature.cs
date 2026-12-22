using System;
using System.Runtime.InteropServices;

namespace TPBootstrapper
{
    // Verify the Authenticode signature and trust chain using Windows' software publisher policy.
    internal static class LauncherSignature
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct TrustFile
        {
            public uint Size;
            [MarshalAs(UnmanagedType.LPWStr)] public string Path;
            public IntPtr Handle, KnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData
        {
            public uint Size;
            public IntPtr PolicyData, SipData;
            public uint UiChoice, RevocationChecks, UnionChoice;
            public IntPtr File;
            public uint StateAction;
            public IntPtr StateData, UrlReference;
            public uint ProviderFlags, UiContext;
            public IntPtr SignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int WinVerifyTrust(IntPtr owner, ref Guid action, ref TrustData data);

        internal static bool IsTrusted(string path)
        {
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
            var data = new TrustData
            {
                Size = (uint)Marshal.SizeOf<TrustData>(),
                UiChoice = 2, // WTD_UI_NONE
                RevocationChecks = 1, // WTD_REVOKE_WHOLECHAIN
                UnionChoice = 1, // WTD_CHOICE_FILE
                ProviderFlags = 0x80, // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
                File = Marshal.AllocHGlobal((int)file.Size)
            };
            try
            {
                Marshal.StructureToPtr(file, data.File, false);
                try { return WinVerifyTrust(new IntPtr(-1), ref action, ref data) == 0; }
                finally { Marshal.DestroyStructure<TrustFile>(data.File); }
            }
            finally { Marshal.FreeHGlobal(data.File); }
        }
    }
}

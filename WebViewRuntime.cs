using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Web.WebView2.Core;

namespace Overgain;

/// <summary>
/// The UI is drawn by Microsoft's WebView2 runtime. Windows 11 has it; Windows 10 usually does,
/// but not always. When it is missing, Microsoft's own small "evergreen" installer is downloaded
/// and run silently. It is only run if it carries a valid Microsoft signature.
/// </summary>
static class WebViewRuntime
{
    const string Bootstrapper = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    public static bool Present
    {
        get
        {
            try { return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
            catch { return false; }
        }
    }

    /// <summary>Downloads and installs the runtime; throws with a text for the user when that fails.</summary>
    public static void Install()
    {
        bool en = Installer.En;
        var file = Path.Combine(Path.GetTempPath(), $"MicrosoftEdgeWebview2Setup-{Guid.NewGuid():N}.exe");
        try
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
                using var from = http.GetStreamAsync(Bootstrapper).GetAwaiter().GetResult();
                using var to = File.Create(file);
                from.CopyTo(to);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException((en ? "Could not download the WebView2 runtime from Microsoft. Check the internet connection and try again. "
                    : "Microsoft에서 WebView2 런타임을 내려받지 못했습니다. 인터넷 연결을 확인하고 다시 시도하세요. ") + $"({ex.Message})");
            }
            if (!SignedByMicrosoft(file))
                throw new InvalidOperationException(en ? "The downloaded WebView2 installer is not signed by Microsoft; it was not run."
                    : "내려받은 WebView2 설치기에 Microsoft 서명이 없어 실행하지 않았습니다.");
            using var p = Process.Start(new ProcessStartInfo(file, "/silent /install") { UseShellExecute = false })!;
            if (!p.WaitForExit(TimeSpan.FromMinutes(15))) { try { p.Kill(); } catch { } }
            if (!Present)
                throw new InvalidOperationException(en ? "The WebView2 runtime could not be installed. Install it from microsoft.com (search: WebView2 Runtime) and run this again."
                    : "WebView2 런타임을 설치하지 못했습니다. microsoft.com에서 \"WebView2 Runtime\"을 설치한 뒤 다시 실행하세요.");
        }
        finally { try { File.Delete(file); } catch { } }
    }

    static bool SignedByMicrosoft(string file)
    {
        var path = Marshal.StringToCoTaskMemUni(file);
        var info = Marshal.AllocCoTaskMem(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(new TrustFile { cbStruct = Marshal.SizeOf<TrustFile>(), pcwszFilePath = path }, info, false);
            var data = new TrustData { cbStruct = Marshal.SizeOf<TrustData>(), dwUIChoice = 2 /* no UI */, dwUnionChoice = 1 /* file */, pFile = info };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            if (WinVerifyTrust(IntPtr.Zero, ref action, ref data) != 0) return false; // signature missing, broken or not trusted
#pragma warning disable SYSLIB0057 // the only API that reads the signer of a signed file
            using var cert = X509Certificate.CreateFromSignedFile(file);
#pragma warning restore SYSLIB0057
            return cert.Subject.Contains("O=Microsoft Corporation", StringComparison.Ordinal);
        }
        catch { return false; }
        finally { Marshal.FreeCoTaskMem(info); Marshal.FreeCoTaskMem(path); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TrustFile { public int cbStruct; public IntPtr pcwszFilePath, hFile, pgKnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    struct TrustData
    {
        public int cbStruct;
        public IntPtr pPolicyCallbackData, pSIPClientData;
        public int dwUIChoice, fdwRevocationChecks, dwUnionChoice;
        public IntPtr pFile;
        public int dwStateAction;
        public IntPtr hWVTStateData, pwszURLReference;
        public int dwProvFlags, dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll")]
    static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);
}

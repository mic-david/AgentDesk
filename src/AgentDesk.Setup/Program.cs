using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentDesk.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool machineReadable = args is ["--preflight", "--json"];
        if (!machineReadable && args.Length != 0 && args is not ["--show-onboarding"])
        {
            Console.Error.WriteLine("用法：AgentDesk.Setup.exe [--show-onboarding | --preflight --json]");
            return 2;
        }
        Report report;
        try
        {
            report = Assessment.Evaluate(LocalChecks.Read());
        }
        catch (Exception ex) when (LocalChecks.IsReadFailure(ex))
        {
            report = new(1, "unknown", "未能读取完整的本机环境",
                "当前账号无法完成工位主机检查。", "请管理员核对本机远程桌面配置与读取权限，再次打开 AgentDesk。",
                RuntimeInformation.OSDescription + " · " + RuntimeInformation.OSArchitecture,
                ".NET " + Environment.Version, "请仅在 Windows 凭据窗口输入当前账号的登录密码。",
                "unknown");
        }
        if (machineReadable)
        {
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            output.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        else
        {
            string extra = "";
            if (report.NativeBuild.HasValue || report.RegistryBuild.HasValue)
                extra += $"\n内核构建  {report.NativeBuild?.ToString() ?? "未知"} / 注册表构建  {report.RegistryBuild?.ToString() ?? "未知"}";
            if (!string.IsNullOrWhiteSpace(report.TermsrvFileVersion))
                extra += $"\ntermsrv.dll  {report.TermsrvFileVersion}";
            string message = $"{report.Title}\n\n{report.Detail}\n\n{report.NextStep}\n\n{report.CredentialHint}\n\n系统  {report.System}{extra}\n运行环境  {report.Runtime}";
            MessageBoxW(IntPtr.Zero, message, "AgentDesk · 工位环境检查", 0x00000040u);
        }
        return 0;
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint options);
}

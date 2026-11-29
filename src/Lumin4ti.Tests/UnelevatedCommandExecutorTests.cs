using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Lumin4ti.Core.Services;
using Lumin4ti.Core.Services.Windows.Actions;

namespace Lumin4ti.Tests;

[TestClass]
public sealed class UnelevatedCommandExecutorTests
{
    [TestMethod]
    [SupportedOSPlatform("windows")]
    public void Explorer検証用アクセスマスクで稼働中プロセスを待機確認できる()
    {
        var process = OpenProcess(
            UnelevatedCommandExecutor.GetShellProcessAccessMask(),
            inheritHandle: false,
            checked((uint)Environment.ProcessId));
        Assert.AreNotEqual(nint.Zero, process);

        try
        {
            Assert.AreEqual(0x00000102u, WaitForSingleObject(process, 0));
        }
        finally
        {
            _ = CloseHandle(process);
        }
    }

    [TestMethod]
    public void 対話シェルはWindows直下のexplorerだけを許可する()
    {
        Assert.IsTrue(UnelevatedCommandExecutor.IsExpectedShellPath(
            @"C:\Windows\explorer.exe",
            @"C:\Windows"));
        Assert.IsTrue(UnelevatedCommandExecutor.IsExpectedShellPath(
            @"c:\windows\EXPLORER.EXE",
            @"C:\Windows"));
        Assert.IsFalse(UnelevatedCommandExecutor.IsExpectedShellPath(
            @"C:\Windows\System32\explorer.exe",
            @"C:\Windows"));
        Assert.IsFalse(UnelevatedCommandExecutor.IsExpectedShellPath(
            @"C:\Users\test\explorer.exe",
            @"C:\Windows"));
    }

    [TestMethod]
    public void 結果パスの不正なnonceを拒否する()
    {
        Assert.Throws<ArgumentException>(() =>
            UnelevatedCommandExecutor.BuildResultPath(
                @"C:\Users\test\AppData\Local",
                @"..\..\Windows\Temp\result"));
    }

    [TestMethod]
    public void PowerShell引数は短いEncodedCommandだけを含む()
    {
        var commandLine = UnelevatedCommandExecutor.BuildPowerShellCommandLine(
            @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe");

        Assert.IsTrue(commandLine.Length < 1024, commandLine.Length.ToString());
        StringAssert.Contains(commandLine, "-NoProfile -NonInteractive -EncodedCommand ");
        Assert.IsFalse(commandLine.Contains("Shell.Application", StringComparison.Ordinal));

        var encoded = commandLine[(commandLine.LastIndexOf(' ') + 1)..];
        var bootstrap = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
        StringAssert.Contains(bootstrap, "$env:LUMIN4TI_SCRIPT_GZIP_B64");
        StringAssert.Contains(bootstrap, "GZipStream");
        StringAssert.Contains(bootstrap, "ScriptBlock");
    }

    [TestMethod]
    public void 長いクイックアクセスscriptは環境ブロック上限内へ圧縮できる()
    {
        // 割り当て済み文字を 26 文字すべて埋め込んだ最長のスクリプトで確かめる。
        var longestScript = QuickAccessSortAction.BuildPowerShellScript(
            Enumerable.Range('A', 26).Select(code => (char)code));
        var encoded = UnelevatedCommandExecutor.EncodeScriptForEnvironment(longestScript);
        var environmentBlock = UnelevatedCommandExecutor.BuildEnvironmentBlock(
            new Dictionary<string, string>
            {
                ["LUMIN4TI_SCRIPT_GZIP_B64"] = encoded,
                ["LUMIN4TI_RESULT_PATH"] = @"C:\Users\test\result.json",
            });

        Assert.IsTrue(environmentBlock.Length < 32767, environmentBlock.Length.ToString());
        Assert.AreEqual(longestScript, DecodeScript(encoded));
    }

    [TestMethod]
    public void ExplorerBroker引数は固定launcherだけをFileで渡す()
    {
        var arguments = UnelevatedCommandExecutor.BuildExplorerBrokerArguments(
            @"C:\Users\test\AppData\Local\Lumin4ti\medium-launchers\operation-0123.ps1");

        Assert.AreEqual(
            "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass " +
            "-WindowStyle Hidden -File \"C:\\Users\\test\\AppData\\Local\\Lumin4ti\\medium-launchers\\operation-0123.ps1\"",
            arguments);
        Assert.IsFalse(arguments.Contains("Shell.Application", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ExplorerBrokerLauncherはscriptを圧縮して安全な環境変数へ渡す()
    {
        const string script = "Write-Output 'safe'";
        var launcher = UnelevatedCommandExecutor.BuildExplorerBrokerLauncherScript(
            script,
            @"C:\Users\O'Brien\result.json",
            @"C:\Users\O'Brien\process.pid");

        StringAssert.Contains(launcher, "$env:LUMIN4TI_RESULT_PATH='C:\\Users\\O''Brien\\result.json'");
        StringAssert.Contains(launcher, "WriteAllText('C:\\Users\\O''Brien\\process.pid'");
        Assert.IsFalse(launcher.Contains(script, StringComparison.Ordinal));

        const string prefix = "$env:LUMIN4TI_SCRIPT_GZIP_B64='";
        var payloadStart = launcher.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length;
        var payloadEnd = launcher.IndexOf("'\r\n", payloadStart, StringComparison.Ordinal);
        Assert.IsTrue(payloadStart >= prefix.Length);
        Assert.IsTrue(payloadEnd > payloadStart);
        Assert.AreEqual(script, DecodeScript(launcher[payloadStart..payloadEnd]));
    }

    [TestMethod]
    public void ExplorerBroker引数はquoteを含むlauncherPathを拒否する()
    {
        Assert.Throws<ArgumentException>(() =>
            UnelevatedCommandExecutor.BuildExplorerBrokerArguments(
                "C:\\Users\\test\\bad\"name.ps1"));
    }

    [TestMethod]
    public void Mediumプロセス起動失敗は両APIのWin32番号を示す()
    {
        var message = UnelevatedCommandExecutor.BuildProcessLaunchFailureMessage(1314, 5);

        StringAssert.Contains(message, "CreateProcessWithTokenW=Win32 1314");
        StringAssert.Contains(message, "CreateProcessAsUserW=Win32 5");
    }

    private static UnelevatedCommandExecutor.LaunchedProcessFacts ValidChildFacts() =>
        new(
            @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
            @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
            SessionId: 1,
            ExpectedSessionId: 1,
            IntegrityRid: 0x2000,
            IsAppContainer: false,
            IsElevated: false,
            SameUser: true);

    [TestMethod]
    public void 再開前検証は想定どおりの停止状態の子を通す()
    {
        Assert.IsNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(ValidChildFacts()));
        Assert.IsNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(
            ValidChildFacts() with { IntegrityRid = 0x1000, ActualPath = @"c:\windows\system32\windowspowershell\v1.0\POWERSHELL.EXE" }));
    }

    [TestMethod]
    public void 再開前検証は実行パス不一致を拒否する()
    {
        Assert.IsNotNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(
            ValidChildFacts() with { ActualPath = @"C:\Windows\System32\cmd.exe" }));
        Assert.IsNotNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(
            ValidChildFacts() with { ActualPath = null }));
        Assert.IsNotNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(
            ValidChildFacts() with { ActualPath = "powershell.exe" }));
    }

    [TestMethod]
    public void 再開前検証はセッション不一致を拒否する()
    {
        Assert.IsNotNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(
            ValidChildFacts() with { SessionId = 0 }));
    }

    [TestMethod]
    public void 再開前検証は高整合性とAppContainerと昇格を拒否する()
    {
        Assert.IsNotNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(
            ValidChildFacts() with { IntegrityRid = 0x3000 }));
        Assert.IsNotNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(
            ValidChildFacts() with { IsAppContainer = true }));
        Assert.IsNotNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(
            ValidChildFacts() with { IsElevated = true }));
    }

    [TestMethod]
    public void 再開前検証は利用者SID不一致を拒否する()
    {
        Assert.IsNotNull(UnelevatedCommandExecutor.FindLaunchedProcessViolation(
            ValidChildFacts() with { SameUser = false }));
    }

    [TestMethod]
    public void 環境ブロックは安定順序で二重null終端になる()
    {
        var block = UnelevatedCommandExecutor.BuildEnvironmentBlock(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Z_VAR"] = "z",
                ["A_VAR"] = "a",
            });

        Assert.AreEqual("A_VAR=a\0Z_VAR=z\0\0", block);
    }

    [TestMethod]
    public void 環境変数名によるblock注入を拒否する()
    {
        Assert.Throws<ArgumentException>(() =>
            UnelevatedCommandExecutor.BuildEnvironmentBlock(
                new Dictionary<string, string> { ["SAFE=EVIL"] = "x" }));
        Assert.Throws<ArgumentException>(() =>
            UnelevatedCommandExecutor.BuildEnvironmentBlock(
                new Dictionary<string, string> { ["SAFE"] = "x\0EVIL=y" }));
    }

    private static string DecodeScript(string encoded)
    {
        using var compressed = new MemoryStream(Convert.FromBase64String(encoded));
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.Unicode);
        return reader.ReadToEnd();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}

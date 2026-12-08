using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Mail;
using System.Text.RegularExpressions;

namespace IpaReleaseDesk;

internal static class TransporterUploader
{
    private const string LauncherName = "iTMSTransporter.cmd";
    private const string DescriptionName = "AppStoreInfo.plist";
    private const string PasswordVariable = "IPA_RELEASE_DESK_TRANSPORTER_PASSWORD";
    private static readonly char[] ShellMetacharacters = ['"', '%', '!', '&', '|', '<', '>', '^'];
    private static readonly Regex SuccessSummary = new(
        @"^\s*[1-9]\d*\s+packages?\s+(?:was|were)\s+(?:uploaded successfully|successfully uploaded)\s*:",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex ProgressPercent = new(
        @"\b(\d{1,3})(?:\.\d+)?\s*%\s*(?:complete(?:d)?)?\s*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string? Detect()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var root = Environment.GetFolderPath(folder);
            if (root.Length == 0)
                continue;

            var candidate = Path.Combine(root, "itms", LauncherName);
            if (File.Exists(candidate))
                return candidate;

            candidate = Path.Combine(root, "itms", "bin", LauncherName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    public static async Task UploadAsync(string transporterPath, string ipaPath, string descriptionPath,
        string email, string password, string? provider, IProgress<UploadProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(transporterPath))
            transporterPath = Detect() ?? throw new InvalidOperationException(
                "未找到 Apple Transporter。请先安装 Windows 版 Transporter，再选择 iTMSTransporter.cmd。");
        transporterPath = Path.GetFullPath(transporterPath.Trim());
        var launcherName = Path.GetFileName(transporterPath);
        var batch = launcherName.Equals(LauncherName, StringComparison.OrdinalIgnoreCase);
        if ((!batch && !launcherName.Equals("iTMSTransporter.exe", StringComparison.OrdinalIgnoreCase)) ||
            !File.Exists(transporterPath))
        {
            throw new ArgumentException("请选择已安装的 Apple Transporter 启动文件 iTMSTransporter.cmd。");
        }

        if (string.IsNullOrWhiteSpace(ipaPath))
            throw new ArgumentException("请选择一个 .ipa 文件。");
        ipaPath = Path.GetFullPath(ipaPath.Trim());
        if (!Path.GetExtension(ipaPath).Equals(".ipa", StringComparison.OrdinalIgnoreCase) || !File.Exists(ipaPath))
            throw new ArgumentException("找不到所选 .ipa 文件。");

        descriptionPath = string.IsNullOrWhiteSpace(descriptionPath)
            ? Path.Combine(Path.GetDirectoryName(ipaPath)!, DescriptionName)
            : Path.GetFullPath(descriptionPath.Trim());
        if (!Path.GetExtension(descriptionPath).Equals(".plist", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(descriptionPath))
        {
            throw new ArgumentException(
                "找不到 AppStoreInfo.plist。请用 Xcode 导出与 IPA 对应的文件，放到 IPA 同目录或手动选择。");
        }

        email = email.Trim();
        password = password.Trim();
        provider = provider?.Trim();
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email || email.StartsWith('-') ||
            email.Any(char.IsWhiteSpace) || email.Any(char.IsControl))
        {
            throw new ArgumentException("请输入 Apple 账户邮箱地址。");
        }

        if (password.Length == 0 || password.Any(char.IsControl))
            throw new ArgumentException("请输入 Apple 账户的 App 专用密码。");
        if (provider is { Length: > 0 } && (provider.StartsWith('-') || provider.Any(char.IsControl)))
            throw new ArgumentException("请输入有效的团队 Provider Short Name。");

        var args = new List<string>
        {
            "-m", "upload", "-assetFile", ipaPath, "-assetDescription", descriptionPath,
            "-u", email, "-p", $"@env:{PasswordVariable}", "-WONoPause", "true", "-v", "informational",
            "-indicator", "true"
        };
        if (!string.IsNullOrWhiteSpace(provider))
            args.AddRange(["-asc_provider", provider]);

        var start = new ProcessStartInfo
        {
            FileName = batch ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : transporterPath,
            WorkingDirectory = Path.GetDirectoryName(transporterPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (batch)
        {
            // cmd strips one enclosing quote pair with /s; every child argument stays quoted.
            start.Arguments = "/d /v:off /s /c \"" + string.Join(" ", args.Prepend(transporterPath).Select(BatchQuote)) + "\"";
            if (start.Arguments.Length > 7900)
                throw new ArgumentException("Transporter 的命令行过长。请缩短所选文件的路径。");
        }
        else
        {
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
        }

        start.Environment[PasswordVariable] = password;
        using var process = new Process { StartInfo = start };
        progress?.Report(new UploadProgress("正在启动 Apple Transporter…"));
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("无法启动 Apple Transporter。");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"无法启动 Apple Transporter：{ex.Message}", ex);
        }
        finally
        {
            start.Environment.Remove(PasswordVariable);
        }

        process.StandardInput.Close();
        var outputLock = new object();
        var tail = new Queue<string>();
        var success = false;
        var assetName = Path.GetFileName(ipaPath);

        async Task ReadOutputAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } raw)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var line = raw.Replace(password, "[已隐藏]", StringComparison.Ordinal);
                int? percent = null;
                if (line.Contains(assetName, StringComparison.OrdinalIgnoreCase))
                {
                    var match = ProgressPercent.Match(line);
                    if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None,
                        CultureInfo.InvariantCulture, out var n) && n <= 100)
                        percent = Math.Min(n, 99);
                }

                lock (outputLock)
                {
                    success |= SuccessSummary.IsMatch(line) ||
                        line.Trim().Equals("UPLOAD SUCCEEDED with no errors", StringComparison.OrdinalIgnoreCase);
                    if (line.Length > 1500)
                        line = line[..1500] + "…";
                    tail.Enqueue(line);
                    if (tail.Count > 8)
                        tail.Dequeue();
                    progress?.Report(new UploadProgress(line, percent));
                }
            }
        }

        try
        {
            await Task.WhenAll(process.WaitForExitAsync(ct), ReadOutputAsync(process.StandardOutput),
                ReadOutputAsync(process.StandardError)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* Already exited. */ }
            catch (Win32Exception) { /* It may have exited while stopping its descendants. */ }
            throw;
        }

        if (process.ExitCode != 0 || !success)
        {
            var message = process.ExitCode != 0
                ? $"Apple Transporter 上传失败（退出码 {process.ExitCode}）。"
                : "Transporter 已退出，但未确认上传成功。请查看日志，并在 App Store Connect 中核对构建后再重试。";
            throw new InvalidOperationException(tail.Count == 0
                ? message
                : message + Environment.NewLine + string.Join(Environment.NewLine, tail));
        }

        progress?.Report(new UploadProgress("Apple Transporter 已确认上传成功，构建仍需等待 Apple 处理。", 100));
    }

    private static string BatchQuote(string value)
    {
        if (value.IndexOfAny(ShellMetacharacters) >= 0 || value.Any(char.IsControl))
            throw new ArgumentException("Transporter 的路径、账户和团队简称不能包含引号、百分号、感叹号或命令行特殊字符。");
        return "\"" + value + "\"";
    }
}

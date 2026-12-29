using System.Diagnostics;
using System.Text;

// Optional checkout evidence; never infer a historical branch from chat text.
internal static class CheckoutBranch
{
    public static string? Read(string workspace)
    {
        try
        {
            var marker = Path.Combine(workspace, ".git");
            if (!File.Exists(marker) && !Directory.Exists(marker)) return null;
            var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8 };
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            foreach (var argument in new[] { "-C", workspace, "symbolic-ref", "--quiet", "--short", "HEAD" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process == null) return null;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(700)) { process.Kill(entireProcessTree: true); return null; }
            var branch = output.GetAwaiter().GetResult().Trim();
            return process.ExitCode == 0 && branch.Length is > 0 and <= 200 && !branch.Any(char.IsWhiteSpace) ? branch : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }
}

using System.Diagnostics;

/// <summary>
/// Containers of a preview copy (COINOP_INSTANCE set) are removed when it stops, however it stops.
/// Aspire removes session containers only on a clean shutdown, and a preview is usually stopped by
/// killing its process tree, which would leave Postgres, RabbitMQ and Azurite running. So each
/// preview labels its containers, sweeps away those of earlier previews whose AppHost is gone, and
/// leaves a watcher behind that removes its own containers once this process exits.
/// </summary>
static class PreviewContainers
{
    public const string Label = "coinop.preview";

    /// <summary>A label value for this run: the AppHost's process id, which the sweep checks.</summary>
    public static string Id { get; } = Environment.ProcessId.ToString();

    public static IResourceBuilder<T> Labelled<T>(this IResourceBuilder<T> container) where T : ContainerResource =>
        container.WithContainerRuntimeArgs("--label", $"{Label}={Id}");

    public static void Start()
    {
        try
        {
            Sweep();
            Watch();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Preview container cleanup is off: {e.Message}");
        }
    }

    /// <summary>Removes preview containers whose AppHost process no longer runs.</summary>
    static void Sweep()
    {
        var listing = Run("docker", "ps", "-a", "--filter", $"label={Label}", "--format", $"{{{{.ID}}}} {{{{.Label \"{Label}\"}}}}");
        var stale = listing
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2))
            .Where(parts => parts.Length == 2 && !Alive(parts[1]))
            .Select(parts => parts[0])
            .ToList();
        if (stale.Count > 0) Run("docker", ["rm", "-f", .. stale]);
    }

    static bool Alive(string pid)
    {
        if (!int.TryParse(pid, out var id)) return false;
        try { return !Process.GetProcessById(id).HasExited; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>
    /// Starts a watcher that waits for this process to exit and then removes its containers. The
    /// watcher is started through a short-lived launcher, so it is no child of this process and
    /// survives the process tree being killed.
    /// </summary>
    static void Watch()
    {
        var remove = $"docker ps -aq --filter label={Label}={Id}";
        if (OperatingSystem.IsWindows())
        {
            var watcher = $"Wait-Process -Id {Id} -ErrorAction SilentlyContinue; $ids = {remove}; if ($ids) {{ docker rm -f $ids | Out-Null }}";
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(watcher));
            // Created through WMI, not Start-Process: the AppHost usually runs inside a job object
            // (dotnet run, the Aspire CLI, Playwright) that kills every process started from it,
            // however indirectly, when the job closes. A WMI-created process is outside that job.
            var launcher = "Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments " +
                $"@{{ CommandLine = 'powershell -NoProfile -WindowStyle Hidden -EncodedCommand {encoded}' }} | Out-Null";
            Launch("powershell", "-NoProfile", "-Command", launcher);
        }
        else
        {
            var watcher = $"while kill -0 {Id} 2>/dev/null; do sleep 2; done; ids=$({remove}); [ -n \"$ids\" ] && docker rm -f $ids >/dev/null";
            Launch("sh", "-c", $"nohup sh -c '{watcher}' >/dev/null 2>&1 &");
        }
    }

    static void Launch(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var launcher = Process.Start(start) ?? throw new InvalidOperationException($"{file} did not start");
        launcher.WaitForExit(10_000);
    }

    static string Run(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{file} did not start");
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(30_000);
        return output;
    }
}

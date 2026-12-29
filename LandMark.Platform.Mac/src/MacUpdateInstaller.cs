using System.Diagnostics;

namespace LandMark.Platform.Mac;

/// <summary>
/// Updates LandMark.app where it is: unpacks the new one beside it and checks it, then a small
/// script swaps the two in one step once LandMark has closed, and opens it again. The old one is kept until the new one
/// has started, and goes back if it doesn't.
/// </summary>
public sealed class MacUpdateInstaller : IUpdateInstaller
{
    private const string BundleId = "io.github.jaredc01.landmark";

    /// <summary>The .app this copy runs from, or null when it isn't in one.</summary>
    private static readonly string? Bundle = FindBundle();

    public string PackageName(string version) => $"LandMark-{version}.app.zip";

    /// <summary>Not from a disk image or macOS's read-only quarantine copy, and only where this account may write.</summary>
    public bool CanInstall { get; } = Bundle != null && !Bundle.Contains("/AppTranslocation/") && IsWritable(Path.GetDirectoryName(Bundle)!);

    private static string? FindBundle()
    {
        // …/LandMark.app/Contents/MacOS/LandMark
        var bundle = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Environment.ProcessPath)));
        return bundle != null && bundle.EndsWith(".app", StringComparison.Ordinal) ? bundle : null;
    }

    private static bool IsWritable(string folder)
    {
        try
        {
            using (File.Create(Path.Combine(folder, $".landmark-{Guid.NewGuid():N}"), 1, FileOptions.DeleteOnClose)) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public async Task<bool> InstallAsync(CheckedPackage package, string workFolder, bool startAtLogin)
    {
        string folder = Path.GetDirectoryName(Bundle!)!, next = Path.Combine(folder, ".LandMark-new.app"), old = Path.Combine(folder, ".LandMark-old.app");
        string unpacked = Path.Combine(folder, ".LandMark-unpacked");
        foreach (var leftover in new[] { next, old, unpacked }) if (Directory.Exists(leftover)) Directory.Delete(leftover, true);
        // ditto also restores the signatures kept beside the libraries.
        await RunAsync("/usr/bin/ditto", package.Open(), "-x", "-k", "-", unpacked);
        Directory.Move(Path.Combine(unpacked, "LandMark.app"), next);
        Directory.Delete(unpacked, true);
        await RunAsync("/usr/bin/codesign", null, "--verify", "--deep", "--strict", next);

        string script = Path.Combine(workFolder, "swap.sh");
        await File.WriteAllTextAsync(script, Swap.ReplaceLineEndings("\n"));
        // Better to find out now than after LandMark has closed.
        await RunAsync("/bin/sh", null, "-n", script);
        // set -m gives the script its own process group, so it outlives LandMark.
        var start = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (var arg in new[]
        {
            "-c", "set -m; /bin/sh \"$@\" >\"$0\" 2>&1 </dev/null &", Path.Combine(workFolder, "swap.log"),
            script, Environment.ProcessId.ToString(), Bundle!, next, old, BundleId, Path.Combine(Path.GetDirectoryName(workFolder)!, IUpdateInstaller.MarkerName),
        }) start.ArgumentList.Add(arg);
        using var _ = Process.Start(start) ?? throw new InvalidOperationException("The update script didn't start.");
        return true;
    }

    /// <summary>
    /// $1 LandMark's process, $2 the app, $3 the new one, $4 where the old one waits, $5 the app's ID, $6 a file the
    /// updated LandMark removes once it has started. The two are exchanged in one step (renamex_np's RENAME_SWAP), so
    /// there's an app in its place whatever happens; a disk that can't do that gets two renames. macOS ties the
    /// Accessibility permission to the exact build, so the old entry is cleared: LandMark asks again, and switching it
    /// on works.
    /// </summary>
    private const string Swap = """
        js='ObjC.bindFunction("renamex_np", ["int", ["char *", "char *", "unsigned int"]]);
        function run(a) { return $.renamex_np(a[0], a[1], 2) === 0 ? "done" : "failed"; }'
        running() { pgrep -f "^$app/Contents/MacOS/" >/dev/null; }
        exchange() {
          [ "$(osascript -l JavaScript -e "$js" "$1" "$2" 2>/dev/null)" = done ] && return 0
          echo "No exchange in one step here."
          mv "$1" "$1.moving" || return 1
          if mv "$2" "$1"; then mv "$1.moving" "$2"; else mv "$1.moving" "$1"; return 1; fi
        }
        app=$2 new=$3 old=$4 started=$6 i=0
        while kill -0 "$1" 2>/dev/null; do
          i=$((i + 1))
          if [ $i -gt 300 ]; then echo "LandMark didn't close."; rm -rf "$new"; exit 1; fi
          sleep 0.2
        done
        if ! exchange "$app" "$new"; then
          echo "The new app couldn't be put in place."
          rm -rf "$new"
          open "$app"
          exit 1
        fi
        mv "$new" "$old" || old=$new
        tccutil reset Accessibility "$5"
        if open "$app"; then
          i=0
          while [ -e "$started" ] && [ $i -lt 300 ]; do i=$((i + 1)); sleep 0.2; done
          if ! [ -e "$started" ]; then rm -rf "$old"; echo "Updated."; exit 0; fi
          # Slow, or waiting for an answer: it's running, so it stays, and so does the old one until the next update.
          if running; then echo "It's running, but hasn't finished starting."; exit 0; fi
        fi
        echo "The new app didn't start. Going back to the old one."
        exchange "$app" "$old" && rm -rf "$old"
        open "$app"
        """;

    private static async Task RunAsync(string tool, Stream? input, params string[] args)
    {
        var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardInput = input != null, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} didn't start.");
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        if (input != null)
        {
            // A tool that stops early closes its end; its exit code and message say why.
            try { await input.CopyToAsync(process.StandardInput.BaseStream); process.StandardInput.Close(); }
            catch (IOException) { }
        }
        await process.WaitForExitAsync();
        await output;
        if (process.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(tool)} {args[0]}: {(await error).Trim()}");
    }
}

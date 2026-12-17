// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using OpenTelemetry.Tests;

namespace OpenTelemetry.Apple.Tests;

/// <summary>
/// Starts the in-process OTLP collector and then drives the iOS test app on a
/// simulator. The device run is executed once for the whole class: the app emits
/// traces, metrics and logs over OTLP/HTTP to the collector and the tests then
/// assert on what was received.
/// </summary>
/// <remarks>
/// Requires macOS with Xcode (for <c>xcrun simctl</c>) and the .NET 'ios'
/// workload. An iOS simulator is booted on demand if one is not already running.
/// The app is built with 'dotnet build', installed with 'xcrun simctl install'
/// and run with 'xcrun simctl launch'; 'dotnet test' cannot drive on-device iOS
/// in the current workload (its Microsoft.Testing.Platform pipe is not reachable
/// from the simulator).
/// </remarks>
public sealed class AppleAppFixture : IAsyncLifetime
{
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private const string BundleIdentifier = "io.opentelemetry.dotnet.apple";
    private const string ResultsDirectoryName = "TestResults";

    private const int MaxInstallAttempts = 3;

    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SimulatorBootTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SimulatorCommandTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SimulatorInstallTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan TestRunTimeout = TimeSpan.FromMinutes(5);

    private readonly StringBuilder log = new();

    private string? simulatorBootedByFixture;

    internal OtlpHttpCollector Collector { get; private set; } = null!;

    internal int DeviceRunExitCode { get; private set; }

    internal string DeviceRunOutput
    {
        get => (field is null ? string.Empty : field + Environment.NewLine) + this.log.ToString();
        private set;
    }

    public async ValueTask InitializeAsync()
    {
        // Bound to the IPv4 loopback address rather than to 'localhost', which
        // would make Kestrel listen on both loopback addresses. The app addresses
        // the collector by literal IP so that NSUrlSession is not left to choose
        // between the two, and this must be the address it chose. Cleartext HTTP
        // to the loopback range is allowed by the App Transport Security policy
        // declared in the app's Info.plist.
        this.Collector = await OtlpHttpCollector.StartAsync("http://127.0.0.1:4318");

        try
        {
            this.RunOnSimulator();
        }
        catch (Exception ex)
        {
            this.Fail(ex.ToString());
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this.simulatorBootedByFixture is not null)
        {
            try
            {
                RunProcess("xcrun", ["simctl", "shutdown", this.simulatorBootedByFixture], null, SimulatorCommandTimeout);
            }
            catch (Exception)
            {
                // Best effort shutdown of the simulator the fixture booted.
            }
        }

        if (this.Collector is not null)
        {
            await this.Collector.DisposeAsync();
        }
    }

    private static string AppleTargetFramework()
    {
        var frameworkName = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;

        if (frameworkName is not null)
        {
            const string Marker = "Version=v";
            var index = frameworkName.IndexOf(Marker, StringComparison.Ordinal);
            if (index >= 0)
            {
                return $"net{frameworkName[(index + Marker.Length)..]}-ios";
            }
        }

        return $"net{Environment.Version.ToString(2)}-ios";
    }

    private static string SimulatorRuntimeIdentifier() =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "iossimulator-arm64"
            : "iossimulator-x64";

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "OpenTelemetry.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Could not locate the repository root (OpenTelemetry.slnx).");
    }

    private static string FindAppBundle(string repoRoot, string projectPath, string runtimeIdentifier)
    {
        var projectName = Path.GetFileNameWithoutExtension(projectPath);

        // The repository builds with UseArtifactsOutput so the bundle lands under
        // artifacts/bin; the per-project bin directory is checked as a fallback in
        // case the output layout changes.
        string[] roots =
        [
            Path.Combine(repoRoot, "artifacts", "bin", projectName),
            Path.Combine(Path.GetDirectoryName(projectPath)!, "bin"),
        ];

        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            var bundle = Directory.EnumerateDirectories(root, "*.app", SearchOption.AllDirectories)
                .Where((p) => p.Contains(runtimeIdentifier, StringComparison.Ordinal))
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .FirstOrDefault();

            if (bundle is not null)
            {
                return bundle;
            }
        }

        throw new InvalidOperationException(
            $"Could not find a built '{projectName}' app bundle for '{runtimeIdentifier}' below: {string.Join(", ", roots)}.");
    }

    private static (int Passed, int Failed, int Skipped)? TryReadResults(string resultsDirectory)
    {
        string[] reports;

        try
        {
            reports = Directory.GetFiles(resultsDirectory, "*.trx");
        }
        catch (DirectoryNotFoundException)
        {
            // The app has not created its results directory yet.
            return null;
        }

        foreach (var report in reports)
        {
            XDocument document;

            try
            {
                document = XDocument.Load(report);
            }
            catch (Exception ex) when (ex is IOException or XmlException)
            {
                // The report is still being written.
                continue;
            }

            var counters = document.Descendants()
                .FirstOrDefault((p) => string.Equals(p.Name.LocalName, "Counters", StringComparison.Ordinal));

            if (counters is null)
            {
                continue;
            }

            // A test can fail in more than one way, all of which are failures here.
            var failed =
                ReadCount(counters, "failed") +
                ReadCount(counters, "error") +
                ReadCount(counters, "timeout") +
                ReadCount(counters, "aborted");

            return (ReadCount(counters, "passed"), failed, ReadCount(counters, "notExecuted"));
        }

        return null;
    }

    private static int ReadCount(XElement counters, string name) =>
        int.TryParse((string?)counters.Attribute(name), CultureInfo.InvariantCulture, out var count) ? count : 0;

    private static void TryCopyDirectory(string source, string destination)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(destination, Path.GetRelativePath(source, file));

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                File.Copy(file, target, overwrite: true);
            }
        }
        catch (Exception)
        {
            // Best effort copy of the on-device results for the CI artifacts.
        }
    }

    private static (int ExitCode, string StandardOutput, string StandardError) RunProcess(
        string fileName,
        string[] arguments,
        string? workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment = null,
        Func<bool>? completed = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        // Stop the persistent build servers from inheriting the redirected handles,
        // otherwise WaitForExit can block on a build server that idle-times-out long
        // after the command itself finished.
        startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");

        var standardOutput = new StringBuilder();
        var standardError = new StringBuilder();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (standardOutput)
                {
                    standardOutput.AppendLine(e.Data);
                }
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (standardError)
                {
                    standardError.AppendLine(e.Data);
                }
            }
        };

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (!WaitForCompletion(process, timeout, completed))
        {
            TryKill(process);

            throw new TimeoutException(
                $"'{fileName}' timed out after {timeout}.{Environment.NewLine}{standardOutput}{standardError}");
        }

        // The process is still running if the completion condition was met before it
        // exited, so stop it now that no more of its output is needed.
        TryKill(process);

        // Wait (again, with no timeout) for the async output handlers to flush.
        process.WaitForExit();

        lock (standardOutput)
        {
            lock (standardError)
            {
                return (process.ExitCode, standardOutput.ToString(), standardError.ToString());
            }
        }
    }

    private static bool WaitForCompletion(Process process, TimeSpan timeout, Func<bool>? completed)
    {
        if (completed is null)
        {
            return process.WaitForExit(timeout);
        }

        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            if (process.WaitForExit(PollInterval) || completed())
            {
                return true;
            }
        }

        return false;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Race shutting down the process
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Kill failed for some reason
        }
    }

    private void RunOnSimulator()
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException(
                "The iOS end-to-end tests require macOS with Xcode and the .NET 'ios' workload installed.");
        }

        var repoRoot = RepoRoot();
        var project = Path.Combine(repoRoot, "test", "OpenTelemetry.Apple.TestApp", "OpenTelemetry.Apple.TestApp.csproj");
        var runtimeIdentifier = SimulatorRuntimeIdentifier();

        // Build the app bundle for the simulator matching the host architecture.
        var (buildExitCode, _, _) = this.Run(
            "dotnet",
            [
                "build",
                project,
                "--configuration",
                Configuration,
                "--framework",
                AppleTargetFramework(),
                "-p:RuntimeIdentifier=" + runtimeIdentifier,
            ],
            repoRoot,
            BuildTimeout);

        if (buildExitCode != 0)
        {
            this.Fail($"The iOS app failed to build with exit code {buildExitCode}.");
            return;
        }

        var appBundle = FindAppBundle(repoRoot, project, runtimeIdentifier);
        var (simulator, alreadyBooted) = this.ResolveSimulator();

        if (!alreadyBooted)
        {
            if (!this.TryBootSimulator(simulator, repoRoot))
            {
                return;
            }

            this.simulatorBootedByFixture = simulator;
        }

        // The simulators of the 'xcode-27' runner images register each runtime twice and,
        // some time after a simulator boots, remove the duplicate, which can take down the
        // booted simulator so that 'simctl install' never returns. A rebooted simulator
        // works, so reboot it and try again (see https://github.com/actions/runner-images/issues/14946
        // and https://github.com/actions/runner-images/issues/15334).
        this.Run("xcrun", ["simctl", "runtime", "list"], repoRoot, SimulatorCommandTimeout);

        var installExitCode = 0;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                (installExitCode, _, _) = this.Run("xcrun", ["simctl", "install", simulator, appBundle], repoRoot, SimulatorInstallTimeout);

                if (installExitCode == 0 || attempt == MaxInstallAttempts)
                {
                    break;
                }

                this.log.AppendLine(CultureInfo.InvariantCulture, $"'simctl install' failed with exit code {installExitCode}. Rebooting the simulator and retrying the install.");
            }
            catch (TimeoutException ex) when (attempt < MaxInstallAttempts)
            {
                this.log.AppendLine(ex.Message).AppendLine("Rebooting the simulator and retrying the install.");
            }

            this.Run("xcrun", ["simctl", "shutdown", simulator], repoRoot, SimulatorCommandTimeout);

            if (!this.TryBootSimulator(simulator, repoRoot))
            {
                return;
            }
        }

        if (installExitCode != 0)
        {
            this.Fail($"Failed to install the iOS app on the simulator with exit code {installExitCode}.");
            return;
        }

        var resultsDirectory = this.ResultsDirectory(simulator);

        // Delete the results of any previous run from the app's data container (which
        // 'simctl install' preserves when replacing an existing copy of the app) so that
        // they cannot be mistaken for the results of this run. This is done from the host
        // rather than with 'simctl uninstall', which can hang on a freshly booted simulator.
        if (resultsDirectory is not null && Directory.Exists(resultsDirectory))
        {
            Directory.Delete(resultsDirectory, recursive: true);
        }

        // '--console-pty' streams the app's stdout and stderr, which is captured for
        // diagnostics. The run is treated as finished once the results have been
        // written rather than once the app exits, because the app is not guaranteed
        // to exit, nor 'simctl launch' to return promptly when it does.
        this.Run(
            "xcrun",
            ["simctl", "launch", "--console-pty", "--terminate-running-process", simulator, BundleIdentifier],
            repoRoot,
            TestRunTimeout,
            completed: () => resultsDirectory is not null && TryReadResults(resultsDirectory) is not null);

        // Make sure the app is not left running in the simulator.
        this.Run("xcrun", ["simctl", "terminate", simulator, BundleIdentifier], repoRoot, SimulatorCommandTimeout);

        var results = this.CollectResults(simulator);

        if (results is null)
        {
            this.Fail("The on-device test run did not write a results summary, so it failed to start or crashed.");
            return;
        }

        var (passed, failed, skipped) = results.Value;

        if (failed != 0 || passed <= 0)
        {
            this.Fail($"The on-device test run reported {passed} passed, {failed} failed and {skipped} skipped test(s).");
            return;
        }

        this.DeviceRunExitCode = 0;
    }

    private bool TryBootSimulator(string simulator, string repoRoot)
    {
        // 'bootstatus -b' boots the simulator if required, then waits for the boot to complete
        var (bootExitCode, _, _) = this.Run("xcrun", ["simctl", "bootstatus", simulator, "-b"], repoRoot, SimulatorBootTimeout);

        if (bootExitCode != 0)
        {
            this.Fail($"Failed to boot the iOS simulator '{simulator}' with exit code {bootExitCode}.");
            return false;
        }

        return true;
    }

    private (string Simulator, bool AlreadyBooted) ResolveSimulator()
    {
        var (exitCode, listOutput, _) = this.Run("xcrun", ["simctl", "list", "devices", "available", "--json"], null, SimulatorCommandTimeout);

        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"'xcrun simctl list devices' failed with exit code {exitCode}.");
        }

        // Runtime keys look like 'com.apple.CoreSimulator.SimRuntime.iOS-18-2'.
        const string RuntimePrefix = "com.apple.CoreSimulator.SimRuntime.iOS-";

        (Version Runtime, string Udid, bool Booted)? candidate = null;

        using var document = JsonDocument.Parse(listOutput);

        foreach (var runtime in document.RootElement.GetProperty("devices").EnumerateObject())
        {
            if (!runtime.Name.StartsWith(RuntimePrefix, StringComparison.Ordinal) ||
                !Version.TryParse(runtime.Name[RuntimePrefix.Length..].Replace('-', '.'), out var version))
            {
                continue;
            }

            foreach (var device in runtime.Value.EnumerateArray())
            {
                if (device.TryGetProperty("isAvailable", out var isAvailable) && !isAvailable.GetBoolean())
                {
                    continue;
                }

                var name = device.TryGetProperty("name", out var nameProperty) ? nameProperty.GetString() : null;
                var udid = device.TryGetProperty("udid", out var udidProperty) ? udidProperty.GetString() : null;

                if (udid is null || name is null || !name.StartsWith("iPhone", StringComparison.Ordinal))
                {
                    continue;
                }

                var booted = string.Equals(
                    device.TryGetProperty("state", out var state) ? state.GetString() : null,
                    "Booted",
                    StringComparison.Ordinal);

                // Prefer a simulator that is already running, otherwise the device
                // with the most recent iOS runtime.
                if (candidate is null ||
                    (booted && !candidate.Value.Booted) ||
                    (booted == candidate.Value.Booted && version > candidate.Value.Runtime))
                {
                    candidate = (version, udid, booted);
                }
            }
        }

        if (candidate is null)
        {
            throw new InvalidOperationException(
                "No available iPhone simulator was found. Install an iOS simulator runtime with Xcode.");
        }

        return (candidate.Value.Udid, candidate.Value.Booted);
    }

    private string? ResultsDirectory(string simulator)
    {
        var (exitCode, standardOutput, _) = this.Run(
            "xcrun",
            ["simctl", "get_app_container", simulator, BundleIdentifier, "data"],
            null,
            SimulatorCommandTimeout);

        return exitCode == 0
            ? Path.Combine(standardOutput.Trim(), "Documents", ResultsDirectoryName)
            : null;
    }

    private (int Passed, int Failed, int Skipped)? CollectResults(string simulator)
    {
        var resultsDirectory = this.ResultsDirectory(simulator);

        if (resultsDirectory is null || !Directory.Exists(resultsDirectory))
        {
            return null;
        }

        // Copy the results written on the device (the TRX report and any failure
        // details) to the host so that CI can upload them as artifacts.
        TryCopyDirectory(resultsDirectory, Path.Combine(AppContext.BaseDirectory, ResultsDirectoryName, "apple-device"));

        var results = TryReadResults(resultsDirectory);

        if (results is not null)
        {
            var (passed, failed, skipped) = results.Value;
            this.log.AppendLine(
                CultureInfo.InvariantCulture,
                $"On-device results: passed={passed}, failed={failed}, skipped={skipped}.");
        }

        return results;
    }

    private (int ExitCode, string StandardOutput, string StandardError) Run(
        string fileName,
        string[] arguments,
        string? workingDirectory,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? environment = null,
        Func<bool>? completed = null)
    {
        this.log.AppendLine("$ " + fileName + " " + string.Join(' ', arguments));

        var result = RunProcess(fileName, arguments, workingDirectory, timeout, environment, completed);

        this.log.Append(result.StandardOutput).Append(result.StandardError);

        return result;
    }

    private void Fail(string reason)
    {
        this.DeviceRunExitCode = 1;
        this.DeviceRunOutput = reason;
    }
}

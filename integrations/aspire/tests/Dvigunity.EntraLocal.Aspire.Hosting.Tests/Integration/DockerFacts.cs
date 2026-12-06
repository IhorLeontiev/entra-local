using System.Diagnostics;
using Xunit;

namespace Dvigunity.EntraLocal.Aspire.Hosting.Tests.Integration;

/// <summary>A fact that is skipped (not failed) when no Docker daemon is reachable.</summary>
public sealed class DockerFactAttribute : FactAttribute
{
    public DockerFactAttribute()
    {
        if (!DockerEnvironment.Available)
            Skip = "Docker is not available (docker info failed).";
    }
}

/// <summary>
/// A fact for features the emulator image under test may lack (SEED_FILE and friends). Runs only when
/// ENTRA_LOCAL_TEST_IMAGE_HAS_SEED_FILE=1 and Docker is available.
/// </summary>
public sealed class SeedFileFactAttribute : FactAttribute
{
    public SeedFileFactAttribute()
    {
        if (!DockerEnvironment.Available)
            Skip = "Docker is not available (docker info failed).";
        else if (Environment.GetEnvironmentVariable("ENTRA_LOCAL_TEST_IMAGE_HAS_SEED_FILE") != "1")
            Skip = "Set ENTRA_LOCAL_TEST_IMAGE_HAS_SEED_FILE=1 to test against an image that supports SEED_FILE.";
    }
}

/// <summary>
/// A fact for the External ID helpers (CIAM issuer, native auth, OTP send callout). Runs only when
/// ENTRA_LOCAL_TEST_IMAGE_HAS_CIAM=1 and Docker is available.
/// </summary>
public sealed class CiamFactAttribute : FactAttribute
{
    public CiamFactAttribute()
    {
        if (!DockerEnvironment.Available)
            Skip = "Docker is not available (docker info failed).";
        else if (!DockerEnvironment.ImageHasCiam)
            Skip = "Set ENTRA_LOCAL_TEST_IMAGE_HAS_CIAM=1 to test against an image with the CIAM issuer, native auth and OTP send callout.";
    }
}

internal static class DockerEnvironment
{
    public static readonly bool Available = Probe();

    /// <summary>ENTRA_LOCAL_TEST_IMAGE_HAS_CIAM=1: the image under test has the External ID features.</summary>
    public static bool ImageHasCiam => Environment.GetEnvironmentVariable("ENTRA_LOCAL_TEST_IMAGE_HAS_CIAM") == "1";

    /// <summary>Image under test: ENTRA_LOCAL_TEST_IMAGE, else the locally built entra-local:aspire-test.</summary>
    public static string Image =>
        Environment.GetEnvironmentVariable("ENTRA_LOCAL_TEST_IMAGE") is { Length: > 0 } image ? image : "entra-local:aspire-test";

    /// <summary>Image of the OTP receiver container: ENTRA_LOCAL_TEST_RECEIVER_IMAGE, else node:24-slim (it only needs node).</summary>
    public static string ReceiverImage =>
        Environment.GetEnvironmentVariable("ENTRA_LOCAL_TEST_RECEIVER_IMAGE") is { Length: > 0 } image ? image : "node:24-slim";

    private static bool Probe()
    {
        try
        {
            return Run("docker", ["info", "--format", "{{.ServerVersion}}"], TimeSpan.FromSeconds(30)).ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Builds the image from this checkout's Dockerfile when it is not present locally.</summary>
    public static void EnsureImage()
    {
        if (Run("docker", ["image", "inspect", Image], TimeSpan.FromSeconds(60)).ExitCode == 0) return;
        if (Environment.GetEnvironmentVariable("ENTRA_LOCAL_TEST_IMAGE") is { Length: > 0 })
        {
            // An explicitly named image (for example the published ghcr.io one) is pulled, never built.
            var pull = Run("docker", ["pull", Image], TimeSpan.FromMinutes(10));
            if (pull.ExitCode != 0)
                throw new InvalidOperationException($"Image '{Image}' (ENTRA_LOCAL_TEST_IMAGE) is not local and could not be pulled: {pull.Output}");
            return;
        }

        var root = FindRepoRoot();
        var build = Run("docker", ["build", "-t", Image, root], TimeSpan.FromMinutes(15));
        if (build.ExitCode != 0)
            throw new InvalidOperationException($"docker build failed ({build.ExitCode}):\n{build.Output}");
    }

    public static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Dockerfile")) && File.Exists(Path.Combine(dir.FullName, "package.json")))
                return dir.FullName;
        throw new DirectoryNotFoundException("Could not find the entra-local repository root (Dockerfile + package.json).");
    }

    public static (int ExitCode, string Output) Run(string file, string[] args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{file} {string.Join(' ', args)} timed out after {timeout}.");
        }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }
}

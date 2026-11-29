using Microsoft.Extensions.Options;

namespace Licenta.Core.Ml;

/// <summary>Bound from the "Ml" section of appsettings.json: how the ML server process is run.</summary>
public sealed class MlOptions
{
    public const string SectionName = "Ml";

    public const int MinIdleShutdownMinutes = 1;
    public const int MaxIdleShutdownMinutes = 120;
    public const int MinStartupTimeoutSeconds = 5;
    public const int MaxStartupTimeoutSeconds = 300;

    /// <summary>
    /// Minutes without any reason to keep the server running after which its process is stopped.
    /// Stopping the process is the only way to give back all of its RAM and VRAM.
    /// </summary>
    public int IdleShutdownMinutes { get; set; } = 10;

    /// <summary>
    /// Folder that holds the Python package and its virtual environment (<c>.venv</c>). Absolute,
    /// or relative to the folder of the executable.
    /// </summary>
    public string ServerDirectory { get; set; } = "ml";

    /// <summary>How long a new process may take until it answers its first request.</summary>
    public int StartupTimeoutSeconds { get; set; } = 60;

    public TimeSpan IdleShutdown => TimeSpan.FromMinutes(IdleShutdownMinutes);

    public TimeSpan StartupTimeout => TimeSpan.FromSeconds(StartupTimeoutSeconds);

    /// <summary>The server folder as a full path. Valid only after <see cref="MlOptionsValidator"/> accepted the options.</summary>
    public string ResolveServerDirectory(string baseDirectory) => Path.GetFullPath(ServerDirectory, baseDirectory);
}

/// <summary>Rejects out-of-range values instead of clamping them, so a typo in the configuration is noticed.</summary>
public sealed class MlOptionsValidator : IValidateOptions<MlOptions>
{
    public ValidateOptionsResult Validate(string? name, MlOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>(3);
        if (options.IdleShutdownMinutes is < MlOptions.MinIdleShutdownMinutes or > MlOptions.MaxIdleShutdownMinutes)
        {
            failures.Add($"Ml:IdleShutdownMinutes must be between {MlOptions.MinIdleShutdownMinutes} and {MlOptions.MaxIdleShutdownMinutes}.");
        }

        if (options.StartupTimeoutSeconds is < MlOptions.MinStartupTimeoutSeconds or > MlOptions.MaxStartupTimeoutSeconds)
        {
            failures.Add($"Ml:StartupTimeoutSeconds must be between {MlOptions.MinStartupTimeoutSeconds} and {MlOptions.MaxStartupTimeoutSeconds}.");
        }

        if (string.IsNullOrWhiteSpace(options.ServerDirectory) || options.ServerDirectory.AsSpan().IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            failures.Add("Ml:ServerDirectory must be a folder path.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

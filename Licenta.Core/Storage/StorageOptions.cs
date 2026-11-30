using Microsoft.Extensions.Options;

namespace Licenta.Core.Storage;

/// <summary>Bound from the "Storage" section of appsettings.json: where images and models are kept on disk.</summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>
    /// Root folder of the data, one sub-folder per project. May contain environment variables
    /// (<c>%LOCALAPPDATA%</c>). Every path the application or the ML server works with is relative
    /// to it and may not leave it. The data belongs to one Windows account, so the default is in
    /// that account's profile, where no other account can write (see <see cref="DataRootGuard"/>).
    /// </summary>
    public string DataRoot { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "Licenta",
        "data");

    /// <summary>The data root as a full path. Valid only after <see cref="StorageOptionsValidator"/> accepted the options.</summary>
    public string ResolveDataRoot() => Path.GetFullPath(Environment.ExpandEnvironmentVariables(DataRoot));
}

/// <summary>The data root must be an absolute folder below a drive or share root, never the root itself.</summary>
public sealed class StorageOptionsValidator : IValidateOptions<StorageOptions>
{
    private const string Failure = "Storage:DataRoot must be an absolute folder path that is not a drive root.";

    public ValidateOptionsResult Validate(string? name, StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Checked before expansion: on Windows the expansion silently cuts the text at a NUL.
        if (string.IsNullOrWhiteSpace(options.DataRoot) || options.DataRoot.Contains('\0', StringComparison.Ordinal))
        {
            return ValidateOptionsResult.Fail(Failure);
        }

        string expanded = Environment.ExpandEnvironmentVariables(options.DataRoot);

        // A '%' left after expansion is a variable that does not exist on this machine.
        if (expanded.Contains('%', StringComparison.Ordinal)
            || expanded.AsSpan().IndexOfAny(Path.GetInvalidPathChars()) >= 0
            || !Path.IsPathFullyQualified(expanded))
        {
            return ValidateOptionsResult.Fail(Failure);
        }

        string full = Path.GetFullPath(expanded);
        return string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase)
            ? ValidateOptionsResult.Fail(Failure)
            : ValidateOptionsResult.Success;
    }
}

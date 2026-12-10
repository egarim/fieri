using System.Security.Cryptography;
namespace Fieri.Core;

// T-FIE-48: creates a new Ed25519 private key file for "fieri key new". The seed is 32 bytes from the
// operating system's cryptographic random generator, written raw to a file that is created new with
// mode 600 (owner read and write only) on Unix. An existing path, including a symbolic link, is never
// opened or overwritten. The seed is never returned, printed or logged: callers get only the loaded key,
// whose public half is the only thing they may show.

/// <summary>Thrown when a new key file cannot be created; the existing file, if any, is left as it was.</summary>
public sealed class KeyGenerationException(string message) : Exception(message);

public static class KeyGeneration
{
    const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>
    /// Writes a random 32-byte Ed25519 seed to <paramref name="path"/>, which must not exist, with mode 600,
    /// and returns the key loaded back from that file (dispose it to clear the seed from memory).
    /// </summary>
    public static SigningKey CreateNew(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        // A dangling symbolic link does not "exist" for File.Exists; FileMode.CreateNew (O_EXCL) refuses it anyway.
        if (File.Exists(full) || Directory.Exists(full))
            throw new KeyGenerationException($"the key file '{path}' already exists; it was not changed.");

        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerReadWrite;

        var seed = RandomNumberGenerator.GetBytes(Ed25519.SeedSize);
        try
        {
            FileStream stream;
            try { stream = new FileStream(full, options); }
            catch (IOException) when (File.Exists(full) || Directory.Exists(full) || IsLink(full))
            {
                throw new KeyGenerationException($"the key file '{path}' already exists; it was not changed.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new KeyGenerationException($"the key file '{path}' could not be created: {ex.Message}");
            }

            // From here the file is ours: any failure removes it so no partial key is left behind.
            try
            {
                using (stream)
                {
                    stream.Write(seed);
                    stream.Flush(flushToDisk: true);
                }
                // The umask can only remove bits from the create mode; set 600 exactly so Load accepts it.
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(full, OwnerReadWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(full);
                throw new KeyGenerationException($"the key file '{path}' could not be written: {ex.Message}");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
        return SigningKey.Load(full);
    }

    static bool IsLink(string path)
    {
        try { return new FileInfo(path).LinkTarget is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

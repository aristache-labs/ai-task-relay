using System.Security.Cryptography;
using System.Text.Json;

namespace AiTaskRelay.Core;

public interface ITaskStore
{
    TaskRecord? Load();
    void Save(TaskRecord task);
}

public sealed class MemoryTaskStore : ITaskStore
{
    private TaskRecord? _task;

    public TaskRecord? Load() => _task;
    public void Save(TaskRecord task) => _task = task;
}

public sealed class EncryptedTaskStore(string path, IKeyProtector keyProtector, bool keepRecovery = false) : ITaskStore
{
    public bool IsDeleted
    {
        get
        {
            try
            {
                _ = File.GetAttributes(path + ".deleted");
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
    }

    public TaskRecord? Load()
    {
        if (IsDeleted)
            return null;

        try
        {
            return ReadCheckpoint(path) ?? (keepRecovery ? ReadCheckpoint(path + ".previous") : null);
        }
        catch (Exception error) when (keepRecovery && IsInvalidCheckpoint(error))
        {
            return ReadCheckpoint(path + ".previous")
                ?? throw new IOException("No valid encrypted checkpoint is available.", error);
        }
    }

    public void Delete()
    {
        // Mark the history deleted before removing any copies recovery could read.
        using (var marker = new FileStream(path + ".deleted", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            marker.WriteByte(1);
            marker.Flush(flushToDisk: true);
        }
        RemoveCheckpointFiles();
    }

    private void RemoveCheckpointFiles()
    {
        File.Delete(path);
        File.Delete(path + ".previous");
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        foreach (var temp in Directory.EnumerateFiles(directory, Path.GetFileName(path) + ".*.tmp"))
            File.Delete(temp);
    }

    private static bool IsInvalidCheckpoint(Exception error) =>
        error is JsonException or CryptographicException or ArgumentException or IOException;

    private TaskRecord? ReadCheckpoint(string file)
    {
        Checkpoint checkpoint;
        try
        {
            checkpoint = JsonSerializer.Deserialize<Checkpoint>(File.ReadAllBytes(file))
                ?? throw new IOException("Checkpoint is empty.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        if (checkpoint.ProtectedKey is not { Length: > 0 } || checkpoint.Nonce is not { Length: 12 } ||
            checkpoint.Tag is not { Length: 16 } || checkpoint.Ciphertext is not { Length: > 0 })
            throw new IOException("Checkpoint fields are invalid.");

        var key = keyProtector.Unprotect(checkpoint.ProtectedKey);
        var plaintext = new byte[checkpoint.Ciphertext.Length];
        try
        {
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(checkpoint.Nonce, checkpoint.Ciphertext, checkpoint.Tag, plaintext);
            return JsonSerializer.Deserialize<TaskRecord>(plaintext)
                ?? throw new IOException("Checkpoint has no task record.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public void Save(TaskRecord task)
    {
        if (IsDeleted)
            throw new InvalidOperationException("The saved conversation was deleted. Start a new conversation explicitly.");
        SaveCheckpoint(task);
    }

    public void StartAfterDeletion(TaskRecord newTask)
    {
        if (!IsDeleted)
            throw new InvalidOperationException("Starting after deletion requires a deletion marker.");

        RemoveCheckpointFiles();
        SaveCheckpoint(newTask);
        File.Delete(path + ".deleted");
    }

    private void SaveCheckpoint(TaskRecord task)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(task);
        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var ciphertext = new byte[plaintext.Length];
        try
        {
            using var cipher = new AesGcm(key, tag.Length);
            cipher.Encrypt(nonce, plaintext, ciphertext, tag);
            var checkpoint = new Checkpoint(keyProtector.Protect(key), nonce, tag, ciphertext);
            WriteCheckpoint(JsonSerializer.SerializeToUtf8Bytes(checkpoint));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private void WriteCheckpoint(byte[] bytes)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (keepRecovery && HasValidCurrent())
                File.Replace(temp, path, path + ".previous");
            else
                File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private bool HasValidCurrent()
    {
        try { return ReadCheckpoint(path) is not null; }
        catch (Exception error) when (IsInvalidCheckpoint(error)) { return false; }
    }

    private sealed record Checkpoint(byte[] ProtectedKey, byte[] Nonce, byte[] Tag, byte[] Ciphertext);
}

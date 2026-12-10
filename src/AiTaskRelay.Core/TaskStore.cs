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

public sealed class EncryptedTaskStore(string path, IKeyProtector keyProtector) : ITaskStore
{
    public TaskRecord? Load()
    {
        Checkpoint checkpoint;
        try
        {
            checkpoint = JsonSerializer.Deserialize<Checkpoint>(File.ReadAllBytes(path))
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
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private sealed record Checkpoint(byte[] ProtectedKey, byte[] Nonce, byte[] Tag, byte[] Ciphertext);
}

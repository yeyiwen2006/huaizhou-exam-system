using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Exam.Application.Activation;
using Microsoft.Extensions.Caching.Memory;

namespace Exam.Server.Runtime;

/// <summary>Reuse a successful password derivation only for the exact verifier read from the database.</summary>
public sealed class CachedDeviceCredentialProtector(IDeviceCredentialProtector inner) : IDeviceCredentialProtector, IDisposable
{
    private readonly MemoryCache _verified = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private readonly byte[] _processKey = RandomNumberGenerator.GetBytes(32);
    private static readonly MemoryCacheEntryOptions EntryOptions =
        new MemoryCacheEntryOptions().SetSize(1).SetSlidingExpiration(TimeSpan.FromMinutes(15));

    public string Protect(string credential)
    {
        var verifier = inner.Protect(credential);
        // The first authenticated request reads the same verifier back from the database.
        // Registration has already paid for the derivation for this exact credential.
        _verified.Set(verifier, HMACSHA256.HashData(_processKey, MemoryMarshal.AsBytes(credential.AsSpan())), EntryOptions);
        return verifier;
    }

    public bool Verify(string credential, string protectedCredential)
    {
        if (string.IsNullOrEmpty(credential) || string.IsNullOrEmpty(protectedCredential))
            return false;

        // Store neither the device secret nor its unkeyed digest. The proof is valid only in this process.
        Span<byte> proof = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_processKey, MemoryMarshal.AsBytes(credential.AsSpan()), proof);
        if (_verified.TryGetValue(protectedCredential, out byte[]? previous) &&
            previous is not null && CryptographicOperations.FixedTimeEquals(proof, previous))
            return true;

        if (!inner.Verify(credential, protectedCredential))
            return false;

        _verified.Set(protectedCredential, proof.ToArray(), EntryOptions);
        return true;
    }

    public void Dispose()
    {
        _verified.Dispose();
        CryptographicOperations.ZeroMemory(_processKey);
    }
}

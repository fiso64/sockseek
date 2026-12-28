using Sockseek.Core;
using System.Buffers.Binary;
using Microsoft.AspNetCore.Identity;

namespace Sockseek.Server.Authentication;

public sealed class AuthenticationOptions
{
    public bool Enabled { get; set; } = true;
    public string Username { get; set; } = "admin";
    public string? PasswordFile { get; set; }
    public string? PasswordHash { get; set; }
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromDays(7);
    public string[] TrustedProxies { get; set; } = ["127.0.0.1", "::1"];
    /// <summary>Domain names the daemon answers to while authentication is off, besides IP addresses and local names.</summary>
    public string[] AllowedHosts { get; set; } = [];

    internal string? PreparePassword()
    {
        if (!Enabled) return null;
        if (string.IsNullOrWhiteSpace(Username) || Username.Length > 200)
            throw new ArgumentException("The web interface username must contain between 1 and 200 characters.");
        if (SessionLifetime <= TimeSpan.Zero || SessionLifetime > TimeSpan.FromDays(365))
            throw new ArgumentException("The web interface session lifetime must be positive and at most 365 days.");
        if ((PasswordFile is null) == (PasswordHash is null))
            throw new ArgumentException("Configure exactly one web interface password file or password hash, or explicitly disable authentication.");
        if (PasswordFile is not null)
            return HashPassword(Utils.ReadSecretFile(PasswordFile));
        try
        {
            byte[] bytes = Convert.FromBase64String(PasswordHash!);
            // Identity v3: marker, PRF, iteration count, salt length, salt, subkey.
            if (bytes.Length < 13 || bytes[0] != 1
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(1)) > 2
                || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(5)) is 0 or > int.MaxValue)
                throw new FormatException();
            uint saltLength = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(9));
            if (saltLength < 16 || saltLength > bytes.Length - 29)
                throw new FormatException();
            return PasswordHash;
        }
        catch (FormatException)
        {
            throw new ArgumentException("Invalid web interface password hash. Generate one with 'sockseek auth hash-password'.");
        }
    }

    public static string HashPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length > 4096)
            throw new ArgumentException("The web interface password must contain between 1 and 4096 characters.");
        return new PasswordHasher<string>().HashPassword("operator", password);
    }

    internal AuthenticationOptions Snapshot() => (AuthenticationOptions)MemberwiseClone();
}

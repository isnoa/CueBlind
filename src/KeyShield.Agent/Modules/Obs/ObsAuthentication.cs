using System.Security.Cryptography;
using System.Text;

namespace KeyShield.Agent.Modules.Obs;

public static class ObsAuthentication
{
    /// <summary>Creates the obs-websocket v5 challenge response.</summary>
    public static string CreateResponse(string password, string salt, string challenge)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentException.ThrowIfNullOrEmpty(salt);
        ArgumentException.ThrowIfNullOrEmpty(challenge);
        return Hash(Hash(password + salt) + challenge);
    }

    private static string Hash(string value)
    {
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}

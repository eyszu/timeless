using System.Security.Cryptography;
using System.Text;

namespace Enigma.Postgres;

/// <summary>SCRAM-SHA-256 (RFC 5802 / 7677), the default PostgreSQL password method since version 14.</summary>
internal sealed class PgScram
{
    private readonly string _password;
    private readonly string _nonce;
    private string _clientFirstBare = "";
    private string _authMessage = "";
    private byte[] _saltedPassword = [];

    public PgScram(string password)
    {
        _password = password;
        _nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
    }

    public byte[] ClientFirst()
    {
        _clientFirstBare = $"n=*,r={_nonce}";
        return Encoding.UTF8.GetBytes("n,," + _clientFirstBare);
    }

    public byte[] ClientFinal(string serverFirst)
    {
        string? r = null, s = null;
        int iterations = 0;
        foreach (string part in serverFirst.Split(','))
        {
            if (part.StartsWith("r=", StringComparison.Ordinal))
            {
                r = part[2..];
            }
            else if (part.StartsWith("s=", StringComparison.Ordinal))
            {
                s = part[2..];
            }
            else if (part.StartsWith("i=", StringComparison.Ordinal))
            {
                iterations = int.Parse(part[2..]);
            }
        }

        if (r == null || s == null || iterations <= 0 || !r.StartsWith(_nonce, StringComparison.Ordinal))
        {
            throw new PgProtocolException("the server's SCRAM challenge is invalid");
        }

        _saltedPassword = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(_password), Convert.FromBase64String(s), iterations, HashAlgorithmName.SHA256, 32);
        byte[] clientKey = HMACSHA256.HashData(_saltedPassword, "Client Key"u8);
        byte[] storedKey = SHA256.HashData(clientKey);
        string withoutProof = $"c=biws,r={r}";
        _authMessage = $"{_clientFirstBare},{serverFirst},{withoutProof}";
        byte[] signature = HMACSHA256.HashData(storedKey, Encoding.UTF8.GetBytes(_authMessage));
        byte[] proof = new byte[clientKey.Length];
        for (int i = 0; i < proof.Length; i++)
        {
            proof[i] = (byte)(clientKey[i] ^ signature[i]);
        }

        return Encoding.UTF8.GetBytes($"{withoutProof},p={Convert.ToBase64String(proof)}");
    }

    public void VerifyServerFinal(string serverFinal)
    {
        if (!serverFinal.StartsWith("v=", StringComparison.Ordinal))
        {
            throw new PgProtocolException("the server's SCRAM verification is missing: " + serverFinal);
        }

        byte[] serverKey = HMACSHA256.HashData(_saltedPassword, "Server Key"u8);
        byte[] expected = HMACSHA256.HashData(serverKey, Encoding.UTF8.GetBytes(_authMessage));
        if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromBase64String(serverFinal[2..])))
        {
            throw new PgProtocolException("the server failed SCRAM verification (wrong server, or a man in the middle)");
        }
    }
}

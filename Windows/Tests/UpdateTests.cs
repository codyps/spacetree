using System;
using System.IO;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Org.BouncyCastle.Security;
using SpaceTree;

static class UpdateTests
{
    static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Invalid update accepted");
    }

    public static void Run()
    {
        byte[] seed = new byte[32], key = new byte[32], signature = new byte[64];
        Ed25519.GeneratePrivateKey(new SecureRandom(), seed);
        Ed25519.GeneratePublicKey(seed, 0, key, 0);
        string publicKey = Convert.ToBase64String(key);
        byte[] data = Encoding.UTF8.GetBytes("verified replacement");
        string message = "SpaceTree-Windows-x64|development|32|0.5.0|" + Update.Hash(data) + "\n";
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        Ed25519.Sign(seed, 0, bytes, 0, bytes.Length, signature, 0);
        string feed = message + Convert.ToBase64String(signature) + "\n";
        var update = Update.Parse(feed, publicKey, "development");
        if (update.Asset != "SpaceTree-0.5.0-development.32-Windows-x64.exe") throw new Exception("Asset mismatch");
        Reject(() => Update.Parse(feed.Replace("|32|", "|33|"), publicKey, "development"));
        Reject(() => Update.Parse(feed, publicKey, "stable"));
        string file = Path.GetTempFileName();
        try
        {
            Reject(() => update.Install(data, file, 32));
            Reject(() => update.Install(new byte[3], file, 31));
            update.Install(data, file, 31);
            if (File.ReadAllText(file) != "verified replacement") throw new Exception("Update replacement failed");
        }
        finally { File.Delete(file); }
    }
}

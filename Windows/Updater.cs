using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace SpaceTree
{
    internal sealed class Update
    {
        public int Build;
        public string Version, Channel, Digest;

        public static void LoadVerifier()
        {
            // Ship the verifier inside the portable executable.
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) => {
                if (new AssemblyName(args.Name).Name != "BouncyCastle.Cryptography") return null;
                using (var stream = typeof(Update).Assembly.GetManifestResourceStream("BouncyCastle.Cryptography.dll"))
                using (var buffer = new MemoryStream())
                {
                    stream.CopyTo(buffer);
                    return Assembly.Load(buffer.ToArray());
                }
            };
        }

        public static Update Parse(string feed, string key, string channel)
        {
            string[] lines = feed.TrimEnd('\n').Split('\n');
            if (lines.Length != 2) throw new InvalidDataException("Invalid Windows feed");
            byte[] message = Encoding.UTF8.GetBytes(lines[0] + "\n");
            byte[] signature = Convert.FromBase64String(lines[1]);
            byte[] publicKey = Convert.FromBase64String(key);
            if (signature.Length != 64 || publicKey.Length != 32 ||
                !Ed25519.Verify(signature, 0, publicKey, 0, message, 0, message.Length))
                throw new InvalidDataException("Windows update signature is invalid");
            string[] fields = lines[0].Split('|');
            int build;
            if (fields.Length != 5 || fields[0] != "SpaceTree-Windows-x64" || fields[1] != channel ||
                !Int32.TryParse(fields[2], out build) || build < 1 ||
                !Regex.IsMatch(fields[3], @"^[0-9]+\.[0-9]+\.[0-9]+$") ||
                !Regex.IsMatch(fields[4], "^[a-f0-9]{64}$"))
                throw new InvalidDataException("Unexpected update channel or version");
            return new Update { Channel = channel, Build = build, Version = fields[3], Digest = fields[4] };
        }

        public static string Hash(byte[] data)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        public string Asset
        {
            get { return String.Format("SpaceTree-{0}-{1}.{2}-Windows-x64.exe", Version, Channel, Build); }
        }

        public void Install(byte[] data, string destination, int installed)
        {
            if (Build <= installed || Hash(data) != Digest)
                throw new InvalidDataException("Invalid update version or checksum");
            string staged = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(data, 0, data.Length);
                file.Flush(true);
            }
            try { File.Replace(staged, destination, null); }
            finally { if (File.Exists(staged)) File.Delete(staged); }
        }
    }

    internal sealed class Updater : IDisposable
    {
        const string Preferences = @"HKEY_CURRENT_USER\Software\SpaceTree";
        const string BaseUrl = "https://github.com/" + BuildInfo.Repository + "/releases/";
        readonly string preference = BuildInfo.Repository + "/" + BuildInfo.Channel;
        readonly HttpClient client = new HttpClient {
            Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = 32 * 1024 * 1024
        };
        readonly Timer timer = new Timer { Interval = 6 * 60 * 60 * 1000 };
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ToolStripMenuItem automatic = new ToolStripMenuItem("Automatic updates on exit");
        readonly Button button;
        readonly Form window;
        Update ready;
        byte[] payload;
        bool checking;

        public Updater(Form owner, Button control)
        {
            window = owner;
            button = control;
            menu.Items.Add("SpaceTree " + BuildInfo.Version + " · " + BuildInfo.Channel + " " + BuildInfo.Number).Enabled = false;
            button.Click += delegate { menu.Show(button, 0, button.Height); };
            if (String.IsNullOrEmpty(BuildInfo.PublicKey))
            {
                menu.Items.Add("Updates disabled in this build").Enabled = false;
                return;
            }

            menu.Items.Add("Check for updates…", null, async (s, e) => await Check(true));
            automatic.Checked = Object.Equals(Registry.GetValue(Preferences, preference, 0), 1);
            automatic.Click += async delegate {
                bool enable = !automatic.Checked;
                try { Registry.SetValue(Preferences, preference, enable ? 1 : 0); }
                catch (Exception ex) { MessageBox.Show(window, ex.Message, "Update preference"); return; }
                automatic.Checked = enable;
                if (enable) await Check(false);
                else
                {
                    payload = null;
                    ready = null;
                    button.Text = "Updates";
                }
            };
            menu.Items.Add(automatic);
            window.Shown += async delegate { if (automatic.Checked) await Check(false); };
            timer.Tick += async delegate { if (automatic.Checked) await Check(false); };
            timer.Start();
            window.FormClosed += delegate { InstallOnExit(); };
        }

        async Task Check(bool manual)
        {
            if (checking) return;
            checking = true;
            button.Enabled = false;
            try
            {
                string route = BuildInfo.Channel.Equals("stable") ? "latest/download/" : "download/development/";
                string feed = await client.GetStringAsync(BaseUrl + route + "windows-x64.txt");
                var update = Update.Parse(feed, BuildInfo.PublicKey, BuildInfo.Channel);
                if (window.IsDisposed || (!manual && !automatic.Checked)) return;
                if (update.Build <= BuildInfo.Number || (ready != null && update.Build <= ready.Build))
                {
                    if (manual) MessageBox.Show(window, ready == null ? "SpaceTree is up to date." :
                        "An update is ready and will install when you close SpaceTree.", "SpaceTree");
                    return;
                }
                if (manual && MessageBox.Show(window, "Download " + update.Asset +
                    " and install it when you close SpaceTree?", "Update available",
                    MessageBoxButtons.YesNo) != DialogResult.Yes) return;

                string tag = update.Channel == "stable" ? "v" + update.Version : "development";
                byte[] data = await client.GetByteArrayAsync(BaseUrl + "download/" + tag + "/" + update.Asset);
                if (window.IsDisposed || (!manual && !automatic.Checked)) return;
                if (Update.Hash(data) != update.Digest) throw new InvalidDataException("Update checksum mismatch");
                ready = update;
                payload = data;
                button.Text = "Update ready";
            }
            catch (Exception ex)
            {
                if (manual && !window.IsDisposed) MessageBox.Show(window, ex.Message, "Update unavailable");
            }
            finally
            {
                checking = false;
                if (!button.IsDisposed) button.Enabled = true;
            }
        }

        void InstallOnExit()
        {
            if (ready == null) return;
            try
            {
                string path = Application.ExecutablePath;
                // Another instance may already have installed a newer version.
                if (FileVersionInfo.GetVersionInfo(path).ProductVersion != Application.ProductVersion) return;
                ready.Install(payload, path, BuildInfo.Number);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not install the update. Run SpaceTree from a writable folder.\n" +
                    ex.Message, "SpaceTree");
            }
        }

        public void Dispose()
        {
            timer.Dispose();
            menu.Dispose();
            client.Dispose();
        }
    }
}

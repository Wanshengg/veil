// veil — WebView2 shell: HTML-интерфейс + наш Go-клиент под ним.
// Собирается csc.exe (C# 5), без SDK и без NuGet на машине пользователя:
// DLL WebView2 и сама страница лежат внутри exe ресурсами.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Renci.SshNet;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace Veil
{
    static class Program
    {
        public const string AppVersion = "0.8.4";   // сверяется с манифестом обновлений
        static string manifestCache = null;

        // Адрес манифеста обновлений выводится из адреса подписки: в публичном
        // репозитории живых хостов нет, а у каждого пользователя свой раздатчик.
        public static string ManifestUrl
        {
            get
            {
                if (manifestCache != null) return manifestCache;
                string sub = "";
                try
                {
                    // адрес раздатчика лежит внутри ключа подписки: v2|sub=<url>|…
                    Store.Load().ForEach(delegate(Profile p) {
                        if (sub.Length > 0 || !p.Key.StartsWith("veil://")) return;
                        string b = p.Key.Substring(7).Replace("-", "+").Replace("_", "/");
                        b += new string('=', (4 - b.Length % 4) % 4);
                        try
                        {
                            string txt = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b));
                            var mm = System.Text.RegularExpressions.Regex.Match(txt, "sub=([^|]+)");
                            if (mm.Success) sub = mm.Groups[1].Value;
                        }
                        catch { }
                    });
                }
                catch { }
                if (sub.Length == 0) { manifestCache = "https://pool.example.com/static/veil.json"; return manifestCache; }
                try
                {
                    var u = new Uri(sub);
                    manifestCache = u.Scheme + "://" + u.Authority + "/static/veil.json";
                }
                catch { manifestCache = "https://pool.example.com/static/veil.json"; }
                return manifestCache;
            }
        }
        public static string RuntimeDir
        {
            get
            {
                string d = Path.Combine(Engine.Dir, "runtime");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        [STAThread]
        static void Main()
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log("fatal: " + e.ExceptionObject);
                SysProxy.Disable();
                KillSwitch.Disengage();
            };
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            try
            {
                Settings.Load();
                SshCreds.Load();             // данные SSH прошлого раза
                NoElevate = ArgOf(Environment.GetCommandLineArgs(), "--no-elevate").Length > 0;
                SysProxy.RestoreIfStale();   // убрать висящий прокси прошлого запуска
                KillSwitch.RestoreIfStale(); // снять висящий firewall-block прошлого запуска
                ExtractAll();      // разложить DLL до первого обращения к WebView2
                InitLoader();      // теперь тип CoreWebView2Environment доступен
                // диагностика: несколько кликов подряд, через ;
                string clicks = ArgOf(Environment.GetCommandLineArgs(), "--clicks=");
                string poolAdd = ArgOf(Environment.GetCommandLineArgs(), "--pool-add=");
                if (poolAdd.Length > 0)
                {
                    PoolHost h = PoolHost.Parse(poolAdd);
                    if (h != null)
                    {
                        if (h.IsPublisher) foreach (PoolHost x in PoolRegistry.Load()) x.IsPublisher = false;
                        PoolRegistry.Add(h);
                        Program.Log("pool-add: " + h.Label + " @ " + h.Host + (h.IsPublisher ? " (раздатчик)" : ""));
                    }
                    return;
                }
                string revName = ArgOf(Environment.GetCommandLineArgs(), "--pool-revoke=");
                if (revName.Length > 0)
                {
                    List<PoolHost> hosts = PoolRegistry.Load();
                    PoolIssue.Result rr = PoolIssue.Revoke(revName, hosts, hosts.Find(x => x.IsPublisher), "");
                    Program.Log("pool-revoke: " + rr.Log.Replace("\n", " | "));
                    return;
                }
                string namesArg = ArgOf(Environment.GetCommandLineArgs(), "--pool-keys");
                if (namesArg.Length > 0)
                {
                    List<PoolHost> hosts = PoolRegistry.Load();
                    string lg;
                    List<string> ns = PoolIssue.NamesOnServers(hosts, hosts.Find(x => x.IsPublisher), "", out lg);
                    Program.Log("pool-keys: " + string.Join(",", ns.ToArray()) + " | " + lg.Replace("\n", " | "));
                    return;
                }
                string issueCfg = ArgOf(Environment.GetCommandLineArgs(), "--pool-issue=");
                if (issueCfg.Length > 0) { RunPoolIssue(issueCfg); return; }
                string delArg = ArgOf(Environment.GetCommandLineArgs(), "--del=");
                if (delArg.Length > 0) { RunProfileDelete(delArg); return; }
                string subTest = ArgOf(Environment.GetCommandLineArgs(), "--sub-test=");
                string patchTest = ArgOf(Environment.GetCommandLineArgs(), "--patch-test=");
                if (patchTest.Length > 0)
                {
                    string[] pa = patchTest.Split('|');
                    try
                    {
                        Engine.ExtractClient();
                        string zstd = Path.Combine(Engine.Dir, "zstd.exe");
                        var psi = new ProcessStartInfo(zstd,
                            "-q -f -d --patch-from=\"" + pa[0] + "\" \"" + pa[1] + "\" -o \"" + pa[2] + "\"")
                        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true };
                        using (Process pz = Process.Start(psi))
                        {
                            string err = pz.StandardError.ReadToEnd();
                            pz.WaitForExit();
                            Program.Log("patch-test: rc=" + pz.ExitCode + " " + err.Trim());
                        }
                    }
                    catch (Exception ex) { Program.Log("patch-test: " + ex.Message); }
                    return;
                }
                if (subTest.Length > 0) { RunSubTest(subTest, false); return; }
                string subAdd = ArgOf(Environment.GetCommandLineArgs(), "--sub-add=");
                if (subAdd.Length > 0) { RunSubTest(subAdd, true); return; }
                string jsonTest = ArgOf(Environment.GetCommandLineArgs(), "--json-test=");
                if (jsonTest.Length > 0)
                {
                    string v = SshText.Unescape(jsonTest);
                    Log("json-test: in=" + jsonTest);
                    Log("json-test: out=" + v + " len=" + v.Length + " exists=" + File.Exists(v));
                    return;
                }
                string sshSave = ArgOf(Environment.GetCommandLineArgs(), "--ssh-save=");
                if (sshSave.Length > 0) { SshCreds.Host = "h"; RunSshCredsTest(sshSave, true); return; }
                string sshShow = ArgOf(Environment.GetCommandLineArgs(), "--ssh-show=");
                if (sshShow.Length > 0) { RunSshCredsTest(sshShow, false); return; }
                string srvTest = ArgOf(Environment.GetCommandLineArgs(), "--srv-test=");
                if (srvTest.Length > 0) { RunServerTest(srvTest); return; }
                string ksSelf = ArgOf(Environment.GetCommandLineArgs(), "--ks-selftest=");
                if (ksSelf.Length > 0) { Log("ks-selftest: " + (KillSwitch.SelfTest() ? "OK" : "FAIL")); return; }
                string shaTest = ArgOf(Environment.GetCommandLineArgs(), "--sha-test=");
                if (shaTest.Length > 0)
                {
                    string[] pp = shaTest.Split(',');
                    Log("sha-test: " + ShaCheck(pp.Length > 0 ? pp[0] : "", pp.Length > 1 ? pp[1] : ""));
                    return;
                }
                string storeTest = ArgOf(Environment.GetCommandLineArgs(), "--store-test=");
                if (storeTest.Length > 0) { Log("store-test: " + (Store.RoundTripTest() ? "OK" : "FAIL")); return; }
                string pcTest = ArgOf(Environment.GetCommandLineArgs(), "--poolcodec-test=");
                if (pcTest.Length > 0) { Log("poolcodec-test: " + (PoolCodecTest() ? "OK" : "FAIL")); return; }
                string zrTest = ArgOf(Environment.GetCommandLineArgs(), "--zaprel-test=");
                if (zrTest.Length > 0) { Log("zaprel-test: " + (Zapret.RelaySelfTest() ? "OK" : "FAIL")); return; }
                string roTest = ArgOf(Environment.GetCommandLineArgs(), "--relayonly-test=");
                if (roTest.Length > 0) { Log("relayonly-test: " + (Zapret.RelayOnlySelfTest() ? "OK" : "FAIL")); return; }
                string issTest = ArgOf(Environment.GetCommandLineArgs(), "--issue-test=");
                if (issTest.Length > 0) { Log("issue-test: " + (PoolIssue.IssueSelfTest() ? "OK" : "FAIL")); return; }
                string ksCycle = ArgOf(Environment.GetCommandLineArgs(), "--ks-cycle=");
                if (ksCycle.Length > 0)
                {
                    Settings.KillSwitch = true;
                    Log("ks-cycle: engage (требует admin)"); KillSwitch.Engage();
                    Thread.Sleep(4000);
                    Log("ks-cycle: disengage"); KillSwitch.Disengage();
                    return;
                }
                // Один экземпляр GUI: два окна дерутся за общий veil-client.exe,
                // порты 1080/8081 и системный прокси — подключение «не работает».
                bool createdNew;
                using (var single = new System.Threading.Mutex(true, @"Local\veil-single-instance", out createdNew))
                {
                    if (!createdNew) { Log("single-instance: приложение уже запущено — второй экземпляр не стартует"); return; }
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                    Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log("ui exception: " + e.Exception); };
                    Application.Run(new Shell(Environment.GetCommandLineArgs()));
                }
            }
            catch (Exception ex)
            {
                Log("main: " + ex);
                MessageBox.Show(ex.ToString(), "veil — ошибка запуска");
            }
        }

        public static string QuoteJs(string s)
        {
            return "'" + (s ?? "").Replace("\\", "\\\\").Replace("'", "\\'") + "'";
        }

        public static bool NoElevate;   // --no-elevate: не поднимать права автоматически

        public static string ArgOf(string[] args, string prefix)
        {
            foreach (string a in args) if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return a.Substring(prefix.Length);
            return "";
        }

        // Самотест крипто пула: round-trip, неверный PSK, порча блоба, чужой ключ.
        public static bool PoolCodecTest()
        {
            try
            {
                string psk = "poolcodec-test-psk-123456";
                string body = "veil-poolcodec-roundtrip-body-0123456789";
                byte[] priv = PoolCodec.NewPrivateKey();
                byte[] pub = PoolCodec.PublicFromPrivate(priv);
                byte[] k = PoolCodec.DeriveKey(psk);
                if (k.Length != 32) { Log("poolcodec: key len " + k.Length); return false; }
                byte[] blob = PoolCodec.Pack(body, priv, psk);
                if (PoolCodec.Unpack(blob, pub, psk) != body) { Log("poolcodec: roundtrip mismatch"); return false; }
                bool threw = false;
                try { PoolCodec.Unpack(blob, pub, "wrong-psk-000000000000"); } catch (Exception) { threw = true; }
                if (!threw) { Log("poolcodec: wrong psk accepted"); return false; }
                byte[] bad = (byte[])blob.Clone();
                bad[bad.Length - 1] ^= 0xFF;
                threw = false;
                try { PoolCodec.Unpack(bad, pub, psk); } catch (Exception) { threw = true; }
                if (!threw) { Log("poolcodec: tamper accepted"); return false; }
                byte[] pub2 = PoolCodec.PublicFromPrivate(PoolCodec.NewPrivateKey());
                threw = false;
                try { PoolCodec.Unpack(blob, pub2, psk); } catch (Exception) { threw = true; }
                if (!threw) { Log("poolcodec: wrong pub accepted"); return false; }
                return true;
            }
            catch (Exception ex) { Log("poolcodec: " + ex.Message); return false; }
        }

        // Выдача персонального ключа подписки без интерфейса.
        // veil.exe --pool-issue=<cfg>  — файл key=value:
        //   name=друг
        //   poolurl=<текущий блоб пула>
        //   signkey=<путь к приватному ключу подписи>
        //   seed=ru-relay.example.com:10000   sni=se.example.com
        //   socks=127.0.0.1:1080
        //   server=<метка>|<host>|<порт>|<юзер>|<секрет>|via|pub
        static void RunPoolIssue(string cfgPath)
        {
            try
            {
                string name = "", poolUrl = "", signKey = "", seed = "", seedSni = "", socks = "";
                var servers = new List<PoolHost>();
                PoolHost publisher = null;

                foreach (string raw in File.ReadAllLines(cfgPath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant(), v = line.Substring(eq + 1).Trim();
                    if (k == "name") name = v;
                    else if (k == "poolurl") poolUrl = v;
                    else if (k == "signkey") signKey = v;
                    else if (k == "seed") seed = v;
                    else if (k == "sni") seedSni = v;
                    else if (k == "socks") socks = v;
                    else if (k == "server" || k == "publisher")
                    {
                        PoolHost h = PoolHost.Parse(v);
                        if (h == null) { Log("pool-issue: плохая строка " + v); continue; }
                        if (k == "publisher") { h.IsPublisher = true; publisher = h; }
                        else servers.Add(h);
                    }
                }

                if (signKey.Length > 0 && File.Exists(signKey)) PoolIssue.ImportSignKey(signKey);
                if (!PoolIssue.HasSignKey) { Log("pool-issue: нет ключа подписи"); return; }

                // текущий список серверов берём из действующего пула
                string ini = Path.Combine(Engine.Dir, "veil.ini");
                string mainPsk = "";
                string iniServer = "";
                if (File.Exists(ini))
                    foreach (string l in File.ReadAllLines(ini))
                    {
                        int e2 = l.IndexOf('=');
                        if (e2 > 0 && l.Substring(0, e2).Trim() == "server") iniServer = l.Substring(e2 + 1).Trim();
                    }
                // PSK берём из зашифрованного хранилища профилей (в ini его больше нет)
                foreach (Profile pr in Store.Load())
                {
                    if (pr.Server == iniServer) { mainPsk = pr.Psk; break; }
                    if (mainPsk.Length == 0) mainPsk = pr.Psk;
                }
                string used;
                PoolDoc doc = PoolClient.Fetch(new[] { poolUrl }, mainPsk, "", PoolClient.PublicKeyB64, out used);
                string json = PoolJson.Write(doc);
                Log("pool-issue: серверов в пуле " + doc.Servers.Count);

                string psk = PoolIssue.NewPsk();
                PoolIssue.Result r = PoolIssue.Issue(name, psk, servers, publisher,
                    poolUrl.Substring(0, poolUrl.LastIndexOf('/')), json, seed, seedSni, socks);

                Log("pool-issue log:\n" + r.Log);
                if (r.Ok) Log("pool-issue KEY: " + r.Key);
            }
            catch (Exception ex) { Log("pool-issue: " + ex); }
        }

        // Удаление профиля без интерфейса: veil.exe --del=<host:port>
        static void RunProfileDelete(string id)
        {
            try
            {
                List<Profile> list = Store.Load();
                int n = list.RemoveAll(x => string.Equals(x.Server, id, StringComparison.OrdinalIgnoreCase));
                Store.Save(list);
                Log("del: удалено " + n + ", осталось " + list.Count);
                foreach (Profile p in list) Log("del:   " + p.Server + "  " + p.Cc + "  " + (p.Sub.Length > 0 ? "подписка" : "свой ключ"));
            }
            catch (Exception ex) { Log("del: " + ex.Message); }
        }

        // Проверка подписки без интерфейса: veil.exe --sub-test=<ключ или файл с ключом>
        // --sub-add добавляет серверы в profiles.txt.
        static void RunSubTest(string arg, bool apply)
        {
            try
            {
                string key = arg.Trim();
                if (File.Exists(key)) key = File.ReadAllText(key).Trim();
                KeyInfo ki = KeyInfo.Parse(key);
                if (ki == null) { Log("sub-test: ключ не распознан"); return; }
                Log("sub-test: v2=" + ki.IsV2 + " sub=" + ki.Sub + " seed=" + ki.Seed + " pskLen=" + ki.Psk.Length +
                    " pk=" + (ki.Pk.Length > 0 ? ki.Pk : "(встроенный)"));

                string used;
                PoolDoc doc = PoolClient.Fetch(ki.Subs, ki.Psk, ki.Pin, ki.Pk, out used);
                Log("sub-test: пул " + (doc.Name.Length > 0 ? doc.Name : "?") + " от " + doc.Issued + " · серверов " + doc.Servers.Count + " · url " + used);
                foreach (PoolServer s in doc.Servers)
                    Log("sub-test:   " + s.Id + " " + s.Endpoint + " [" + string.Join(",", s.Ports.ConvertAll(x => x.ToString()).ToArray()) + "] " + s.Cc + " " + s.Country + (s.Up ? "" : " (down)"));

                List<Profile> list = Subs.Build(key, ki, doc);
                Log("sub-test: профилей " + list.Count);

                if (apply)
                {
                    List<Profile> existing = Store.Load();
                    int added = 0;
                    foreach (Profile p in list)
                        if (!existing.Exists(x => string.Equals(x.Server, p.Server, StringComparison.OrdinalIgnoreCase)))
                        { existing.Add(p); added++; }
                    Store.Save(existing);
                    Log("sub-add: добавлено " + added + ", всего " + existing.Count);
                    foreach (Profile p in existing) Log("sub-add:   " + p.Sub + " " + p.Server + " " + p.Cc);
                }
            }
            catch (Exception ex) { Log("sub-test: ОШИБКА " + ex.Message); }
        }

        // Проверка сохранения данных SSH: --ssh-save="host|user|secret" пишет,
        // --ssh-show="-" читает обратно и пишет в лог, что получилось.
        static void RunSshCredsTest(string arg, bool save)
        {
            if (save)
            {
                string[] p = arg.Split('|');
                SshCreds.Host = p.Length > 0 ? p[0] : "";
                SshCreds.User = p.Length > 1 ? p[1] : "root";
                SshCreds.Secret = p.Length > 2 ? p[2] : "";
                SshCreds.Save();
                Log("ssh-save: written host=" + SshCreds.Host + " user=" + SshCreds.User
                    + " secretLen=" + SshCreds.Secret.Length);
            }
            else
            {
                SshCreds.Host = ""; SshCreds.User = ""; SshCreds.Secret = "";
                bool ok = SshCreds.Load();
                Log("ssh-show: ok=" + ok + " host=" + SshCreds.Host + " user=" + SshCreds.User
                    + " secretLen=" + SshCreds.Secret.Length + " secret=" + SshCreds.Secret);
            }
        }

        // Диагностика SSH/ключей без интерфейса: veil.exe --srv-test=C:\path\srv.txt
        // файл: host=..., port=22, user=root, key=... или pass=...
        static void RunServerTest(string cfgPath)
        {
            try
            {
                SshTarget t = new SshTarget();
                foreach (string raw in File.ReadAllLines(cfgPath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int i = line.IndexOf('=');
                    if (i < 0) continue;
                    string k = line.Substring(0, i).Trim().ToLowerInvariant();
                    string v = line.Substring(i + 1).Trim();
                    if (k == "host") t.Host = v;
                    else if (k == "port") t.Port = Convert.ToInt32(v);
                    else if (k == "user") t.User = v;
                    else if (k == "key") t.KeyPath = v;
                    else if (k == "pass") t.Password = v;
                }
                Log("srv-test: connecting " + t.Host + " as " + t.User + " key=" + t.KeyPath);
                using (SshClient sc = ServerSetup.Connect(t))
                {
                    Log("srv-test: ok");
                    Log("srv-test: cn=" + ServerSetup.CertName(sc));
                    Log("srv-test: pin=" + ServerSetup.Pin(sc));
                    Log("srv-test: keys=" + string.Join(",", ServerSetup.Keys(sc)));
                }
                MessageBox.Show("SSH ok", "veil — тест сервера");
            }
            catch (Exception ex)
            {
                Log("srv-test: FAILED " + ex);
                MessageBox.Show(ex.ToString(), "veil — тест сервера");
            }
        }

        static Assembly Resolve(object sender, ResolveEventArgs e)
        {
            string name = new AssemblyName(e.Name).Name + ".dll";
            string path = Path.Combine(RuntimeDir, name);
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ExtractAll()
        {
            Extract("Microsoft.Web.WebView2.Core.dll");
            Extract("Microsoft.Web.WebView2.WinForms.dll");
            Extract("WebView2Loader.dll");
            Extract("Renci.SshNet.dll");
            Extract("BouncyCastle.Cryptography.dll");
            Extract("System.Numerics.Vectors.dll");
            Extract("System.Runtime.CompilerServices.Unsafe.dll");
            Extract("System.Buffers.dll");
            Extract("System.Memory.dll");
            Extract("Microsoft.Bcl.AsyncInterfaces.dll");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void InitLoader()
        {
            CoreWebView2Environment.SetLoaderDllFolderPath(RuntimeDir);
            Log("loader ready: " + RuntimeDir);
        }

        static string Extract(string name)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string res = null;
            foreach (string n in asm.GetManifestResourceNames())
                if (n.EndsWith(name, StringComparison.OrdinalIgnoreCase)) { res = n; break; }
            string dst = Path.Combine(RuntimeDir, name);
            if (res == null) return dst;
            using (Stream s = asm.GetManifestResourceStream(res))
            {
                bool same = File.Exists(dst) && new FileInfo(dst).Length == s.Length;
                if (!same)
                    using (FileStream f = File.Create(dst)) s.CopyTo(f);
            }
            return dst;
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // Светлая рамка окна: тёмный системный заголовок спорит с бумажным интерфейсом
        // Заголовок окна под тему интерфейса: dark=1 — тёмный, 0 — светлый.
        // 20 — DWMWA_USE_IMMERSIVE_DARK_MODE, 35 — DWMWA_CAPTION_COLOR (BGR),
        // 36 — DWMWA_TEXT_COLOR.
        public static void ForceLightTitleBar(IntPtr hwnd, int dark)
        {
            try
            {
                int useDark = dark == 1 ? 1 : 0;
                DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));

                int caption = dark == 1 ? 0x00121212 : 0x00EFF4F6;   // BGR: #121212 / #F6F4EF
                int textCol = dark == 1 ? 0x00EDEDED : 0x001D1816;   // BGR: #EDEDED / #16181D
                DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
                DwmSetWindowAttribute(hwnd, 36, ref textCol, sizeof(int));
            }
            catch { }
        }

        // fail-closed проверка SHA-256 для самообновления: "ok" только если ожидаемый
        // sha — корректные 64 hex-символа И совпал с фактически скачанным.
        public static string ShaCheck(string expected, string got)
        {
            if (expected == null || expected.Length != 64) return "no-sha";
            foreach (char c in expected) if (!Uri.IsHexDigit(c)) return "bad-sha";
            if (got == null || got.Length != 64) return "bad-got";
            if (!string.Equals(expected, got, StringComparison.OrdinalIgnoreCase)) return "mismatch";
            return "ok";
        }

        public static void Log(string msg)
        {
            try
            {
                File.AppendAllText(Path.Combine(Engine.Dir, "app.log"),
                    DateTime.Now.ToString("HH:mm:ss") + " " + msg + Environment.NewLine);
            }
            catch { }
        }
    }

    /* ── хранилище профилей ─────────────────────────────────────────────── */

    class Profile
    {
        public string Key = "", Server = "", Sni = "", Fp = "chrome", Psk = "", Pin = "";
        public string Cc = "", Country = "", ExitIp = "";
        public string City = "";         // подпись из пула: город или маршрут («через РУ»)
        public string Sub = "";          // id подписки, если сервер пришёл из пула
        public int[] Ports = null;       // порты из пула, по порядку
        public int Ping;
        public string Title
        {
            get { int i = Server.IndexOf(':'); return i > 0 ? Server.Substring(0, i) : Server; }
        }
    }

    static class Store
    {
        static string File2 { get { return Path.Combine(Engine.Dir, "profiles.txt"); } }
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("VEILDP1\n");

        static bool HasMagic(byte[] b)
        {
            if (b.Length < Magic.Length) return false;
            for (int i = 0; i < Magic.Length; i++) if (b[i] != Magic[i]) return false;
            return true;
        }

        public static List<Profile> Load() { return LoadFrom(File2); }
        public static void Save(List<Profile> list) { SaveTo(File2, list); }

        // Файл шифруется DPAPI (CurrentUser). Legacy plaintext распознаётся и мигрирует.
        public static List<Profile> LoadFrom(string path)
        {
            List<Profile> list = new List<Profile>();
            if (!File.Exists(path)) return list;
            byte[] raw = File.ReadAllBytes(path);
            string text;
            bool legacy;
            if (HasMagic(raw))
            {
                byte[] enc = new byte[raw.Length - Magic.Length];
                Array.Copy(raw, Magic.Length, enc, 0, enc.Length);
                text = Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(enc, null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
                legacy = false;
            }
            else
            {
                text = Encoding.UTF8.GetString(raw);
                legacy = true;
            }
            foreach (string line0 in text.Split('\n'))
            {
                string line = line0.TrimEnd('\r');
                if (line.Trim().Length == 0) continue;
                string[] f = line.Split('\t');
                Profile p = Codec.ToProfile(f[0]);
                if (p == null) continue;
                string host0 = p.Server;
                int c0 = host0.LastIndexOf(':');
                if (c0 > 0) host0 = host0.Substring(0, c0);
                System.Net.IPAddress ip0;
                if (System.Net.IPAddress.TryParse(host0, out ip0)) continue; // ключи по IP больше не нужны
                if (f.Length > 1) p.Cc = f[1];
                if (f.Length > 2) p.Country = f[2];
                if (f.Length > 3) p.ExitIp = f[3];
                if (f.Length > 4) p.Pin = f[4].Trim();
                if (f.Length > 5) p.Sub = f[5].Trim();
                if (f.Length > 6 && f[6].Trim().Length > 0) p.Server = f[6].Trim();
                if (f.Length > 7 && f[7].Trim().Length > 0)
                    p.Ports = Array.ConvertAll(f[7].Trim().Split(','), x => int.Parse(x.Trim()));
                if (f.Length > 8) p.City = f[8].Trim();
                list.Add(p);
            }
            if (legacy) SaveTo(path, list);   // миграция plaintext -> DPAPI
            return list;
        }

        public static void SaveTo(string path, List<Profile> list)
        {
            StringBuilder sb = new StringBuilder();
            foreach (Profile p in list)
                sb.AppendLine(p.Key + "\t" + p.Cc + "\t" + p.Country + "\t" + p.ExitIp + "\t" + p.Pin +
                              "\t" + p.Sub + "\t" + p.Server +
                              "\t" + (p.Ports == null ? "" : string.Join(",", Array.ConvertAll(p.Ports, x => x.ToString()))) +
                              "\t" + p.City);
            byte[] enc = System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(sb.ToString()), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            using (FileStream fs = File.Create(path))
            {
                fs.Write(Magic, 0, Magic.Length);
                fs.Write(enc, 0, enc.Length);
            }
        }

        // round-trip + миграция: на диске шифр (psk не виден), данные совпадают, legacy перешифровывается
        public static bool RoundTripTest()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "veil-store-test-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                string key = ServerSetup.Encode("example.com:443|example.com|chrome|test-psk-1234567890", "");
                Profile p = Codec.ToProfile(key);
                if (p == null) return false;
                p.Cc = "DE"; p.Country = "Germany"; p.ExitIp = "203.0.113.9";
                p.Sub = "s1"; p.City = "Frankfurt"; p.Ports = new int[] { 443, 8443 };
                List<Profile> a = new List<Profile>(); a.Add(p);
                SaveTo(tmp, a);
                byte[] raw = File.ReadAllBytes(tmp);
                bool encrypted = HasMagic(raw) && Encoding.UTF8.GetString(raw).IndexOf("test-psk-1234567890") < 0;
                List<Profile> b = LoadFrom(tmp);
                bool roundtrip = b.Count == 1 && b[0].Key == p.Key && b[0].Psk == "test-psk-1234567890" &&
                                 b[0].Server == p.Server && b[0].City == "Frankfurt" &&
                                 b[0].Ports != null && b[0].Ports.Length == 2 && b[0].ExitIp == "203.0.113.9";
                File.WriteAllText(tmp, p.Key + "\tDE\tGermany\t203.0.113.9\t\ts1\t" + p.Server + "\t443,8443\tFrankfurt\n", new UTF8Encoding(false));
                List<Profile> c = LoadFrom(tmp);
                bool migrated = c.Count == 1 && c[0].Key == p.Key && HasMagic(File.ReadAllBytes(tmp));
                return encrypted && roundtrip && migrated;
            }
            catch { return false; }
            finally { try { File.Delete(tmp); } catch { } }
        }
    }

    static class Settings
    {
        public static bool Split = true, KillSwitch = true, Autostart = false, Tun = false, Onboarded = false;
        public static string Dns = "Через туннель";
        public static string Theme = "system";   // light | dark | system

        static string File2 { get { return Path.Combine(Engine.Dir, "settings.ini"); } }

        public static void Load()
        {
            if (!File.Exists(File2)) return;
            foreach (string l in File.ReadAllLines(File2))
            {
                string[] kv = l.Split(new[] { '=' }, 2);
                if (kv.Length != 2) continue;
                string k = kv[0].Trim(), v = kv[1].Trim();
                if (k == "split") Split = v != "0";
                if (k == "kill") KillSwitch = v != "0";
                if (k == "autostart") Autostart = v != "0";
                if (k == "tun") Tun = v != "0";
                if (k == "onboarded") Onboarded = v != "0";
                if (k == "dns") Dns = v;
                if (k == "theme") Theme = v;
            }
        }

        public static void Save()
        {
            File.WriteAllText(File2, "split=" + (Split ? "1" : "0") + "\nkill=" + (KillSwitch ? "1" : "0") +
                "\nautostart=" + (Autostart ? "1" : "0") + "\ntun=" + (Tun ? "1" : "0") +
                "\nonboarded=" + (Onboarded ? "1" : "0") +
                "\ndns=" + Dns + "\ntheme=" + Theme + "\n");
        }

        // Системная тема: Windows хранит её в AppsUseLightTheme (0 — тёмная).
        public static bool OsPrefersDark()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (k == null) return false;
                    object v = k.GetValue("AppsUseLightTheme");
                    return v != null && Convert.ToInt32(v) == 0;
                }
            }
            catch { return false; }
        }

        public static bool ResolveDark()
        {
            if (Theme == "dark") return true;
            if (Theme == "light") return false;
            return OsPrefersDark();
        }

        public static void ApplyAutostart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (k == null) return;
                    if (Autostart) k.SetValue("veil", "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue("veil", false);
                }
            }
            catch { }
        }
    }

    static class Codec
    {
        public static Profile ToProfile(string key)
        {
            KeyInfo ki = KeyInfo.Parse(key);
            if (ki == null || ki.Server.Length == 0) return null;
            Profile x = new Profile();
            x.Key = key.Trim();
            x.Server = ki.Server;
            x.Sni = ki.Sni;
            x.Fp = ki.Fp;
            x.Psk = ki.Psk;
            x.Pin = ki.Pin;
            return x;
        }
    }

    /* ── системный прокси ───────────────────────────────────────────────── */

    static class SysProxy
    {
        const string RegPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        [DllImport("wininet.dll", SetLastError = true)]
        static extern bool InternetSetOption(IntPtr h, int opt, IntPtr buf, int len);

        static string Bak { get { return Path.Combine(Engine.Dir, "proxy.bak"); } }

        public static void Enable()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath, true))
                {
                    if (k == null) return;
                    if (!File.Exists(Bak))
                        File.WriteAllText(Bak, k.GetValue("ProxyEnable", 0) + "\n" + k.GetValue("ProxyServer", ""));
                    k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                    k.SetValue("ProxyServer", "http=127.0.0.1:8081;https=127.0.0.1:8081;socks=127.0.0.1:1080", RegistryValueKind.String);
                    k.SetValue("ProxyOverride", "<local>", RegistryValueKind.String);
                }
            }
            catch { }
            Refresh();
        }

        // Если приложение упало, в реестре остаётся наш прокси без живого клиента —
        // браузеры показывают «нет подключения». Возвращаем как было при старте.
        public static void RestoreIfStale()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath, false))
                {
                    if (k == null) return;
                    int en = Convert.ToInt32(k.GetValue("ProxyEnable", 0));
                    string srv = Convert.ToString(k.GetValue("ProxyServer", ""));
                    bool ours = en == 1 && srv.IndexOf("127.0.0.1:8081", StringComparison.Ordinal) >= 0;
                    bool clientUp = Process.GetProcessesByName("veil-client").Length > 0;
                    if (ours && !clientUp)
                    {
                        Program.Log("proxy: найден наш висящий прокси, восстанавливаю");
                        Disable();
                    }
                }
            }
            catch (Exception ex) { Program.Log("proxy restore: " + ex.Message); }
        }

        public static void Disable()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath, true))
                {
                    if (k == null) return;
                    int en = 0; string srv = "";
                    if (File.Exists(Bak))
                    {
                        string[] ln = File.ReadAllLines(Bak);
                        if (ln.Length > 0) int.TryParse(ln[0], out en);
                        if (ln.Length > 1) srv = ln[1];
                        File.Delete(Bak);
                    }
                    k.SetValue("ProxyEnable", en, RegistryValueKind.DWord);
                    if (srv.Length > 0) k.SetValue("ProxyServer", srv, RegistryValueKind.String);
                }
            }
            catch { }
            Refresh();
        }

        static void Refresh()
        {
            try
            {
                InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
                InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
            }
            catch { }
        }
    }

    /* ── kill switch: блокировка исходящего трафика при обрыве туннеля ──────
       Windows Firewall: явное block-правило перебивает allow, поэтому «разрешить
       только veil-client» делается через default-outbound=block + allow-правила
       для клиента/DNS/DHCP. Политика сохраняется в .bak и восстанавливается при
       успехе/ручном отключении/выходе. Без admin — молча пропускаем (TUN сам
       элевейтится). Остаточный риск: жёсткое убийство процесса оставляет block до
       следующего запуска — RestoreIfStale снимает его при старте. */

    static class KillSwitch
    {
        static bool engaged;
        static string Bak { get { return Path.Combine(Engine.Dir, "killswitch.bak"); } }
        const string RClient = "veil-ks-client", RDns = "veil-ks-dns", RDhcp = "veil-ks-dhcp";

        static string Run(string exe, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } }
                    return o;
                }
            }
            catch (Exception ex) { Program.Log("killswitch run: " + ex.Message); return ""; }
        }
        static string Netsh(string a) { return Run("netsh", "advfirewall " + a); }
        static string Ps(string cmd) { return Run("powershell", "-NoProfile -NonInteractive -Command \"" + cmd.Replace("\"", "\\\"") + "\""); }

        static void AddAllows()
        {
            Netsh("firewall delete rule name=\"" + RClient + "\"");
            Netsh("firewall delete rule name=\"" + RDns + "\"");
            Netsh("firewall delete rule name=\"" + RDhcp + "\"");
            Netsh("firewall add rule name=\"" + RClient + "\" dir=out action=allow program=\"" + Engine.ClientPath + "\" enable=yes profile=any");
            Netsh("firewall add rule name=\"" + RDns + "\" dir=out action=allow protocol=udp remoteport=53 enable=yes profile=any");
            Netsh("firewall add rule name=\"" + RDhcp + "\" dir=out action=allow protocol=udp remoteport=67,68 enable=yes profile=any");
        }
        static void DelAllows()
        {
            Netsh("firewall delete rule name=\"" + RClient + "\"");
            Netsh("firewall delete rule name=\"" + RDns + "\"");
            Netsh("firewall delete rule name=\"" + RDhcp + "\"");
        }

        // сохранить текущую политику (locale-independent: enum Name/Action из PowerShell)
        static void SavePolicy()
        {
            string o = Ps("Get-NetFirewallProfile | ForEach-Object { $_.Name + '=' + $_.DefaultInboundAction + ',' + $_.DefaultOutboundAction }");
            var sb = new System.Text.StringBuilder();
            foreach (string ln in o.Split('\n'))
            {
                string t = ln.Trim();
                if (t.IndexOf('=') > 0 && (t.StartsWith("Domain") || t.StartsWith("Private") || t.StartsWith("Public")))
                    sb.Append(t).Append('\n');
            }
            if (sb.Length > 0) File.WriteAllText(Bak, sb.ToString());
        }
        static void RestorePolicy()
        {
            if (!File.Exists(Bak)) { Netsh("set allprofiles firewallpolicy blockinbound,allowoutbound"); return; }
            foreach (string ln in File.ReadAllLines(Bak))
            {
                int eq = ln.IndexOf('='); if (eq <= 0) continue;
                string name = ln.Substring(0, eq).Trim().ToLowerInvariant();
                string[] act = ln.Substring(eq + 1).Trim().Split(',');
                if (act.Length < 2) continue;
                string inh = act[0].Trim().ToLowerInvariant(), outb = act[1].Trim().ToLowerInvariant();
                if (inh == "notconfigured") inh = "block";   // дефолт Windows: inbound block
                if (outb == "notconfigured") outb = "allow";  // дефолт Windows: outbound allow
                Netsh("set " + name + "profile firewallpolicy " + inh + "inbound," + outb + "outbound");
            }
            try { File.Delete(Bak); } catch { }
        }

        public static bool IsEngaged { get { return engaged; } }

        public static void Engage()
        {
            if (engaged || !Settings.KillSwitch) return;
            if (!Shell.IsAdmin()) { Program.Log("killswitch: нет прав администратора — блокировка не включена"); return; }
            try
            {
                if (!File.Exists(Bak)) SavePolicy();
                AddAllows();                                   // сначала allow, чтобы не было окна без клиента
                Netsh("set allprofiles firewallpolicy blockinbound,blockoutbound");
                engaged = true;
                Program.Log("killswitch: исходящий трафик заблокирован (кроме veil-client/DNS/DHCP)");
            }
            catch (Exception ex) { Program.Log("killswitch engage: " + ex.Message); }
        }

        public static void Disengage()
        {
            if (!engaged && !File.Exists(Bak)) return;
            try
            {
                RestorePolicy();                               // сначала политику, потом убрать allow
                DelAllows();
                engaged = false;
                Program.Log("killswitch: блокировка снята, сеть восстановлена");
            }
            catch (Exception ex) { Program.Log("killswitch disengage: " + ex.Message); }
        }

        // приложение упало/убито — block мог остаться. Снимаем при старте, если клиента нет.
        public static void RestoreIfStale()
        {
            try
            {
                bool ours = File.Exists(Bak) || Netsh("firewall show rule name=\"" + RClient + "\"").IndexOf(RClient, StringComparison.Ordinal) >= 0;
                bool clientUp = Process.GetProcessesByName("veil-client").Length > 0;
                if (ours && !clientUp) { Program.Log("killswitch: найден висящий block, снимаю"); Disengage(); }
            }
            catch (Exception ex) { Program.Log("killswitch restore: " + ex.Message); }
        }

        // безопасная проверка plumbing (add/show/delete allow-правила) БЕЗ смены политики
        public static bool SelfTest()
        {
            const string n = "veil-ks-selftest";
            Netsh("firewall delete rule name=\"" + n + "\"");
            Netsh("firewall add rule name=\"" + n + "\" dir=out action=allow program=\"" + Engine.ClientPath + "\" enable=yes profile=any");
            string shown = Netsh("firewall show rule name=\"" + n + "\"");
            bool ok = shown.IndexOf(n, StringComparison.Ordinal) >= 0;
            Netsh("firewall delete rule name=\"" + n + "\"");
            string after = Netsh("firewall show rule name=\"" + n + "\"");
            bool removed = after.IndexOf(n, StringComparison.Ordinal) < 0;
            Program.Log("killswitch selftest: add/show=" + ok + " delete=" + removed);
            return ok && removed;
        }
    }

    /* ── движок: запуск veil-client.exe ─────────────────────────────────── */

    static class Engine
    {
        public static readonly List<string> Log = new List<string>();

        public static string Dir
        {
            get
            {
                string d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "veil");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string ClientPath { get { return Path.Combine(Dir, "veil-client.exe"); } }
        public static string IniPath { get { return Path.Combine(Dir, "veil.ini"); } }
        public static string CurrentPsk = "";   // PSK уходит клиенту через env VEIL_PSK, не plaintext в ini

        public static void ExtractClient()
        {
            ExtractRes("veil-client.exe", ClientPath, true);
            // wintun нужен рядом с клиентом для TUN-режима
            ExtractRes("wintun.dll", Path.Combine(Dir, "wintun.dll"), false);
            ExtractRes("zstd.exe", Path.Combine(Dir, "zstd.exe"), false);
        }

        static void ExtractRes(string suffix, string dst, bool required)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string name = null;
            foreach (string n in asm.GetManifestResourceNames())
                if (n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { name = n; break; }
            if (name == null)
            {
                if (required) throw new Exception(suffix + " not embedded");
                return;
            }
            using (Stream s = asm.GetManifestResourceStream(name))
            {
                // Сравниваем содержимое, а не длину: два разных билда легко
                // совпадают по размеру, и тогда на диске оставался старый клиент.
                var buf = new byte[s.Length];
                int read = 0;
                while (read < buf.Length)
                {
                    int n = s.Read(buf, read, buf.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (File.Exists(dst))
                {
                    try
                    {
                        byte[] cur = File.ReadAllBytes(dst);
                        if (cur.Length == read && SameBytes(cur, buf)) return;
                    }
                    catch { }
                    try { File.Delete(dst); } catch { }
                }
                File.WriteAllBytes(dst, buf);
            }
        }

        static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        // Российский выход: берём сервер из подписки с кодом страны RU.
        public static string RuExitServer = "", RuExitSni = "";

        public static void WriteIni(Profile p)
        {
            // Раздельного туннелирования больше нет: локальная сеть идёт напрямую,
            // российские адреса — через РУ-сервер, остальное — через основной туннель.
            string extra = "";
            if (RuExitServer.Length > 0)
                extra = "ru-exit = " + RuExitServer + "\n" +
                        "ru-exit-sni = " + (RuExitSni.Length > 0 ? RuExitSni : RuExitServer.Split(':')[0]) + "\n" +
                        "ru-exit-ports = 8443,2083,9443\n";

            CurrentPsk = p.Psk;   // передадим через env, в файл не пишем
            File.WriteAllText(IniPath,
                "server = " + p.Server + "\n" +
                (p.Ports != null && p.Ports.Length > 0 ? "ports  = " + string.Join(",", Array.ConvertAll(p.Ports, x => x.ToString())) + "\n" : "") +
                "sni    = " + p.Sni + "\n" +
                "socks  = 127.0.0.1:1080\n" +
                "fp     = " + p.Fp + "\n" +
                (p.Pin.Length > 0 ? "pin    = " + p.Pin + "\n" : "") +
                "direct  = true\n" + extra, new UTF8Encoding(false));
        }

        public static Process Start()
        {
            ExtractClient();
            // убрать хвосты прошлых запусков: они держат 1080/8081
            foreach (Process old in Process.GetProcessesByName("veil-client"))
            {
                try { old.Kill(); old.WaitForExit(2000); } catch { }
            }
            Thread.Sleep(200);
            string args = "-config \"" + IniPath + "\"";
            if (Settings.Tun) args += " -tun -tun-mtu 1400";
            if (Settings.KillSwitch) args += " -fail-closed";
            ProcessStartInfo psi = new ProcessStartInfo(ClientPath, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.EnvironmentVariables["VEIL_PSK"] = CurrentPsk;
            psi.RedirectStandardError = true;
            psi.RedirectStandardOutput = true;
            Process p = new Process();
            p.StartInfo = psi;
            p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { Add(e.Data); };
            p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { Add(e.Data); };
            p.Start();
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();
            return p;
        }

        static void Add(string line)
        {
            if (line == null) return;
            if (line.Length > 20 && line[4] == '/' && line[7] == '/' && line[13] == ':') line = line.Substring(11);
            lock (Log) { Log.Add(line); if (Log.Count > 400) Log.RemoveAt(0); }
        }

        public static bool WaitListen(int ms)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < end)
            {
                try
                {
                    using (TcpClient c = new TcpClient())
                    {
                        IAsyncResult ar = c.BeginConnect("127.0.0.1", 1080, null, null);
                        if (ar.AsyncWaitHandle.WaitOne(300) && c.Connected) return true;
                    }
                }
                catch { }
                Thread.Sleep(120);
            }
            return false;
        }

        public static string Tail(int n)
        {
            lock (Log)
            {
                int from = Math.Max(0, Log.Count - n);
                StringBuilder sb = new StringBuilder();
                for (int i = from; i < Log.Count; i++) sb.AppendLine(Log[i]);
                return sb.ToString();
            }
        }
    }

    /* ── SOCKS-проба: реальный запрос через туннель ─────────────────────── */

    static class Probe
    {
        public static string Get(string host, string path, int timeoutMs)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    c.ReceiveTimeout = timeoutMs;
                    c.Connect("127.0.0.1", 1080);
                    NetworkStream s = c.GetStream();
                    s.ReadTimeout = timeoutMs;
                    s.Write(new byte[] { 5, 1, 0 }, 0, 3);
                    byte[] r = new byte[2];
                    if (s.Read(r, 0, 2) != 2 || r[1] != 0) return null;
                    byte[] hb = Encoding.ASCII.GetBytes(host);
                    byte[] req = new byte[5 + hb.Length + 2];
                    req[0] = 5; req[1] = 1; req[2] = 0; req[3] = 3; req[4] = (byte)hb.Length;
                    Array.Copy(hb, 0, req, 5, hb.Length);
                    req[5 + hb.Length] = 0; req[6 + hb.Length] = 80;
                    s.Write(req, 0, req.Length);
                    byte[] rep = new byte[4];
                    if (s.Read(rep, 0, 4) != 4 || rep[1] != 0) return null;
                    byte[] skip = new byte[6];
                    if (rep[3] == 1) s.Read(skip, 0, 6);
                    else if (rep[3] == 4) { byte[] s16 = new byte[18]; s.Read(s16, 0, 18); }
                    else { int l = s.ReadByte(); byte[] sN = new byte[l + 2]; s.Read(sN, 0, sN.Length); }
                    byte[] get = Encoding.ASCII.GetBytes(
                        "GET " + path + " HTTP/1.0\r\nHost: " + host + "\r\nUser-Agent: veil/1\r\nConnection: close\r\n\r\n");
                    s.Write(get, 0, get.Length);
                    MemoryStream ms = new MemoryStream();
                    byte[] buf = new byte[8192];
                    while (true)
                    {
                        int n = s.Read(buf, 0, buf.Length);
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                        if (ms.Length > 65536) break;
                    }
                    string all = Encoding.UTF8.GetString(ms.ToArray());
                    int body = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    return body >= 0 ? all.Substring(body + 4) : all;
                }
            }
            catch { return null; }
        }

        public static int TcpPing(string host, int port, int timeoutMs)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    DateTime t0 = DateTime.Now;
                    IAsyncResult ar = c.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return 0;
                    c.EndConnect(ar);
                    return (int)(DateTime.Now - t0).TotalMilliseconds;
                }
            }
            catch { return 0; }
        }
    }

    /* ── состояние и мост в JS ──────────────────────────────────────────── */

    class Core
    {
        public bool ZapPausedByTun = false;   // zapret переведён в relay-only ради TUN (вернуть полный при отключении)

        public string Note = "";   // что показать вместо «рукопожатие»""".replace('"""','')
        public readonly List<Profile> Profiles = Store.Load();
        public string State = "disconnected";
        public int Selected = 0;
        public bool CheckOk;
        public string CheckText = "";
        public int UptimeSec;
        public int LastPing;
        public readonly List<int> PingSeries = new List<int>();
        public string Cc = "", Country = "", ExitIp = "";
        public Process Proc;

        public Profile Current
        {
            get { return Profiles.Count == 0 ? null : Profiles[Math.Max(0, Math.Min(Selected, Profiles.Count - 1))]; }
        }

        // РУ-выход берём из подписки: сервер с кодом страны RU.
        void ApplyRuExit(Profile current)
        {
            Profile ru = Profiles.Find(x => x.Cc == "RU");
            // если сам туннель уже российский — отдельный выход не нужен
            if (ru != null && current != null && string.Equals(ru.Server, current.Server, StringComparison.OrdinalIgnoreCase))
                ru = null;
            Engine.RuExitServer = ru != null ? ru.Server : "";
            Engine.RuExitSni = ru != null ? ru.Sni : "";
            if (ru != null) Program.Log("ru-exit: " + ru.Server + " (sni=" + ru.Sni + ")");
        }

        public void OpenTunnel()
        {
            if (Profiles.Count == 0) { State = "error"; return; }
            Profile p = Current;
            // Первое плечо клиент→РУ на портах каскадного релея режется ТСПУ
            // волнами: desync-им их. Перезапускаем свой zapret под новые порты
            // ДО killswitch (иначе пробы стратегии не пройдут). Чужой zapret
            // (Zapret Client) не трогаем — veil с ним не уживается, см. лог.
            Zapret.RelayPorts = p.Ports != null ? string.Join(",", p.Ports) : "";
            if (Zapret.IsRunning && !Zapret.ForeignRunning)
            {
                try
                {
                    string cur = Zapret.RunningStrategy;
                    Zapret.Stop();
                    if (cur.Length > 0) Zapret.Start(cur); else Zapret.StartBest();
                }
                catch (Exception ex) { Program.Log("zapret: перезапуск под порты релея — " + ex.Message); }
            }
            State = "connecting";
            KillSwitch.Engage();   // fail-closed на время подключения
            try
            {
                ApplyRuExit(p);
                // TUN: полный zapret перехватывает 443 и ломает tun2socks (трафик
                // wintun-адаптера). Вместо него — урезанный winws ТОЛЬКО на порты
                // релея: десинхронизирует первое плечо клиент→РУ на физическом
                // интерфейсе, не трогая трафик TUN. Проверено вживую: 10 МБ/с, exit SE.
                if (Settings.Tun)
                {
                    try
                    {
                        Zapret.StartRelayOnly(Zapret.RelayPorts);
                        ZapPausedByTun = true;
                        Program.Log("zapret: TUN — winws только на порты релея (" + Zapret.RelayPorts + ")");
                    }
                    catch (Exception zx)
                    {
                        Program.Log("zapret: relay-only для TUN не запущен — " + zx.Message);
                    }
                }
                Engine.WriteIni(p);
                // Волны блокировок: одна неудачная попытка не значит «нет связи».
                // Пробуем до 4 раз с паузой, каждый раз заново перебирая порты.
                bool ok = false;
                for (int attempt = 1; attempt <= 4; attempt++)
                {
                    Proc = Engine.Start();
                    if (Engine.WaitListen(9000) && !Proc.HasExited) { ok = true; break; }
                    Program.Log("connect: попытка " + attempt + " не прошла ("
                        + (Proc.HasExited ? "клиент вышел, код " + Proc.ExitCode : "нет туннеля") + ")");
                    Kill();
                    if (attempt < 4)
                    {
                        Note = "Пробую ещё раз (" + attempt + " из 3)";
                        Thread.Sleep(4000);
                    }
                }
                if (!ok)
                {
                    Note = "";
                    Program.Log("connect: все попытки не прошли");
                    State = "error";
                    Kill();
                    KillSwitch.Engage();
                    return;
                }
                Note = "";
                SysProxy.Enable();
                KillSwitch.Disengage();   // туннель поднят — снимаем блокировку
                State = "connected";
                UptimeSec = 0;
                PingSeries.Clear();
                ThreadPool.QueueUserWorkItem(delegate { Measure(); });
            }
            catch (Exception ex)
            {
                Program.Log("connect: " + ex);
                State = "error";
                Kill();
                KillSwitch.Engage();
            }
        }

        void Measure()
        {
            string host = Current.Server;
            string h = host.Split(':')[0];
            int port = 443;
            int ci = host.IndexOf(':');
            if (ci > 0) int.TryParse(host.Substring(ci + 1), out port);

            LastPing = Probe.TcpPing(h, port, 4000);

            // каскад поднимается дольше порта 443: если первый замер не удался — повторяем
            for (int attempt = 0; attempt < 3 && string.IsNullOrEmpty(ExitIp); attempt++)
            {
                if (attempt > 0) System.Threading.Thread.Sleep(4000);
                string body = Probe.Get("ip-api.com", "/json/?fields=status,country,countryCode,query", 12000);
                if (body == null) continue;
                Cc = Json(body, "countryCode") ?? "";
                Country = Json(body, "country") ?? "";
                ExitIp = Json(body, "query") ?? "";
                Profile p = Current;
                if (p != null && Cc.Length == 2)
                {
                    p.ExitIp = ExitIp;
                    if (p.Sub.Length == 0) { p.Cc = Cc; p.Country = Country; }   // у подписки страна из пула
                    Store.Save(Profiles);
                }
            }
            // ip-api иногда не отвечает через каскад — берём IP из второго источника
            if (string.IsNullOrEmpty(ExitIp))
            {
                string ip = Probe.Get("api.ipify.org", "/", 8000);
                if (ip != null)
                {
                    ip = ip.Trim();
                    if (ip.Length >= 7 && ip.IndexOf('.') > 0 && ip.Length < 20) ExitIp = ip;
                }
            }

            string probe = Probe.Get("example.com", "/", 12000);
            CheckOk = probe != null && probe.IndexOf("Example Domain", StringComparison.Ordinal) >= 0;
            CheckText = CheckOk ? "проверка ok · " + LastPing + " мс" : "нет ответа через туннель";
        }

        static string Json(string s, string key)
        {
            string pat = "\"" + key + "\":\"";
            int i = s.IndexOf(pat, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            i += pat.Length;
            int j = s.IndexOf('"', i);
            return j > i ? SshText.Unescape(s.Substring(i, j - i)) : null;
        }

        public void Kill()
        {
            try { if (Proc != null && !Proc.HasExited) { Proc.Kill(); Proc.WaitForExit(2500); } } catch { }
            if (Settings.Tun) CleanupTunRoute();
            Proc = null;
            SysProxy.Disable();
            if (State == "connected" || State == "connecting") State = "disconnected";

            // zapret был в relay-only ради TUN — возвращаем полную стратегию, туннеля больше нет
            if (ZapPausedByTun)
            {
                ZapPausedByTun = false;
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        string id = Zapret.StartBest();
                        Program.Log("zapret: возвращён после TUN · " + id);
                    }
                    catch (Exception ex) { Program.Log("zapret: вернуть после TUN не удалось — " + ex.Message); }
                });
            }
        }

        // жёсткое убийство клиента не даёт ему убрать маршрут — чистим сами
        public static void CleanupTunRoute()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("route",
                    "delete 0.0.0.0 mask 0.0.0.0 198.18.0.1");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                Process.Start(psi);
            }
            catch { }
        }

        public void Tick()
        {
            if (Proc != null && Proc.HasExited && (State == "connected" || State == "connecting"))
            {
                State = "error";
                Kill();
                KillSwitch.Engage();   // неожиданный обрыв — блокируем утечку
            }
            if (State == "connected")
            {
                UptimeSec++;
                if (LastPing > 0)
                {
                    PingSeries.Add(LastPing + new Random().Next(-3, 4));
                    if (PingSeries.Count > 40) PingSeries.RemoveAt(0);
                }
            }
        }
    }


    /* ── приложения: запуск через прокси ────────────────────────────────── */

    class AppEntry
    {
        public string Name = "", Path = "";
        public bool On = true;
    }

    static class Apps
    {
        static string File2 { get { return System.IO.Path.Combine(Engine.Dir, "apps.json"); } }

        public static List<AppEntry> Load()
        {
            List<AppEntry> list = new List<AppEntry>();
            try
            {
                if (!File.Exists(File2)) return list;
                string raw = File.ReadAllText(File2);
                foreach (string chunk in raw.Split(new[] { "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] f = chunk.Split('\t');
                    if (f.Length < 3) continue;
                    AppEntry a = new AppEntry();
                    a.Name = f[0]; a.Path = f[1]; a.On = f[2] == "1";
                    list.Add(a);
                }
            }
            catch { }
            return list;
        }

        public static void Save(List<AppEntry> list)
        {
            StringBuilder sb = new StringBuilder();
            foreach (AppEntry a in list)
                sb.Append(a.Name).Append('\t').Append(a.Path).Append('\t').Append(a.On ? "1" : "0").Append('\n');
            File.WriteAllText(File2, sb.ToString(), new UTF8Encoding(false));
        }

        static readonly string[] Chromium = { "chrome", "msedge", "brave", "opera", "vivaldi", "yandex", "browser" };

        public static string Launch(AppEntry a)
        {
            string exe = System.IO.Path.GetFileNameWithoutExtension(a.Path).ToLowerInvariant();
            ProcessStartInfo psi = new ProcessStartInfo(a.Path);
            if (!a.On) { Process.Start(psi); return exe + " (без туннеля)"; }
            bool chromium = Array.IndexOf(Chromium, exe) >= 0;

            if (chromium)
            {
                psi.Arguments = "--proxy-server=\"http://127.0.0.1:8081\" --proxy-bypass-list=\"<local>\"";
            }
            else if (exe == "firefox")
            {
                string prof = System.IO.Path.Combine(Engine.Dir, "ffprofile");
                Directory.CreateDirectory(prof);
                File.WriteAllText(System.IO.Path.Combine(prof, "prefs.js"),
                    "user_pref(\"network.proxy.type\", 1);\n" +
                    "user_pref(\"network.proxy.http\", \"127.0.0.1\");\n" +
                    "user_pref(\"network.proxy.http_port\", 8081);\n" +
                    "user_pref(\"network.proxy.ssl\", \"127.0.0.1\");\n" +
                    "user_pref(\"network.proxy.ssl_port\", 8081);\n" +
                    "user_pref(\"network.proxy.allow_hijacking_localhost\", true);\n");
                psi.Arguments = "-profile \"" + prof + "\" -no-remote";
            }
            else
            {
                psi.EnvironmentVariables["HTTP_PROXY"] = "http://127.0.0.1:8081";
                psi.EnvironmentVariables["HTTPS_PROXY"] = "http://127.0.0.1:8081";
                psi.EnvironmentVariables["ALL_PROXY"] = "socks5://127.0.0.1:1080";
                psi.EnvironmentVariables["NO_PROXY"] = "localhost,127.0.0.1";
            }
            psi.UseShellExecute = false;
            Process.Start(psi);
            return exe;
        }
    }

    class Shell : Form
    {
        readonly Core core = new Core();
        readonly List<AppEntry> apps = Apps.Load();
        WebView2 web;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        bool ready;

        readonly bool autoConnect;
        readonly string openTab = "";

        public Shell(string[] args)
        {
            foreach (string a in args)
            {
                if (string.Equals(a, "--connect", StringComparison.OrdinalIgnoreCase)) autoConnect = true;
                if (a.StartsWith("--tab=", StringComparison.OrdinalIgnoreCase)) openTab = a.Substring(6);
            }
            Text = "veil";
            ClientSize = new Size(420, 860);
            MinimumSize = new Size(380, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(10, 12, 17);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            SizeGripStyle = SizeGripStyle.Show;
            Settings.Load();
            Program.ForceLightTitleBar(Handle, Settings.ResolveDark() ? 1 : 0);
            try
            {
                using (Stream ico = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("veil.ico"))
                    if (ico != null) Icon = new System.Drawing.Icon(ico);
            }
            catch { }

            web = new WebView2();
            web.Dock = DockStyle.Fill;
            Controls.Add(web);

            // трей: окно уходит туда по кнопке «свернуть», двойной клик возвращает
            try
            {
                tray = new NotifyIcon();
                using (Stream ico = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("veil.ico"))
                    if (ico != null) tray.Icon = new System.Drawing.Icon(ico);
                if (tray.Icon == null) tray.Icon = SystemIcons.Application;
                tray.Text = "veil";
                var menu = new ContextMenuStrip();
                menu.Items.Add("Показать", null, delegate { ShowFromTray(); });
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("Выход", null, delegate { tray.Visible = false; Application.Exit(); });
                tray.ContextMenuStrip = menu;
                tray.DoubleClick += delegate { ShowFromTray(); };
                tray.Visible = true;
                Resize += delegate { if (WindowState == FormWindowState.Minimized) HideToTray(); };
                FormClosing += delegate
                {
                    if (tray != null) tray.Visible = false;
                    try { if (Zapret.IsRunning) Zapret.Stop(); } catch { }
                };
            }
            catch (Exception ex) { Program.Log("tray: " + ex.Message); }

            Load += async delegate
            {
                try
                {
                    string uiDir = Path.Combine(Engine.Dir, "ui");
                    Directory.CreateDirectory(uiDir);
                    string ui = Path.Combine(uiDir, "index.html");
                    foreach (string f in new[] { "index.html", "tokens.css", "app.css", "app.js" })
                        ExtractUiFile(f, Path.Combine(uiDir, f));
                    Program.Log("ui: " + ui);
                    Program.Log("step: create env");
                    CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, Program.RuntimeDir);
                    Program.Log("step: env ok");
                    await web.EnsureCoreWebView2Async(env);
                    Program.Log("step: core ok");
                    web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    web.CoreWebView2.Settings.IsStatusBarEnabled = false;
                    web.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    // Auto: страница получает системный prefers-color-scheme, режим «Системная» работает честно
                    web.CoreWebView2.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Auto;
                    web.CoreWebView2.WebMessageReceived += OnMessage;
                    web.CoreWebView2.Navigate(new Uri(ui).AbsoluteUri);

                    System.Windows.Forms.Timer probeTimer = new System.Windows.Forms.Timer();
                    probeTimer.Interval = 2500;
                    probeTimer.Tick += async delegate
                    {
                        probeTimer.Stop();
                        try
                        {
                            string probe = await web.CoreWebView2.ExecuteScriptAsync(
                                "JSON.stringify({ui:!!window.VEIL_UI,wv:!!(window.chrome&&window.chrome.webview),err:window.__veilErr||null,view:document.getElementById('view').innerHTML.length})");
                            Program.Log("page probe: " + probe);
                            if (openTab.Length > 0)
                                await web.CoreWebView2.ExecuteScriptAsync(
                                    "document.querySelector('.tab[data-tab=" + openTab + "]').click()");
                            // диагностика: выбрать профиль по индексу и подключиться
                            string pickArg = Program.ArgOf(Environment.GetCommandLineArgs(), "--pick=");
                            if (pickArg.Length > 0)
                            {
                                int idx;
                                if (TryElevateForTun()) return;
                                if (int.TryParse(pickArg, out idx) && idx >= 0 && idx < core.Profiles.Count)
                                {
                                    core.Selected = idx;
                                    Program.Log("debug pick: " + idx + " " + core.Profiles[idx].Server + " sub=" + core.Profiles[idx].Sub);
                                    ThreadPool.QueueUserWorkItem(delegate { core.OpenTunnel(); BeginInvoke(new MethodInvoker(Push)); });
                                }
                                else Program.Log("debug pick: индекса " + pickArg + " нет (профилей " + core.Profiles.Count + ")");
                            }
                            // несколько кликов подряд: --clicks=[data-action=settings];[data-action=server]
                            string clicksArg = Program.ArgOf(Environment.GetCommandLineArgs(), "--clicks=");
                            if (clicksArg.Length > 0)
                            {
                                foreach (string one in clicksArg.Split(';'))
                                {
                                    if (one.Trim().Length == 0) continue;
                                    Program.Log("debug clicks: " + one);
                                    await web.CoreWebView2.ExecuteScriptAsync(
                                        "(() => { const el = document.querySelector(" + Program.QuoteJs(one.Trim()) + "); if (!el) return 'нет элемента'; el.click(); return 'ok'; })()");
                                    await System.Threading.Tasks.Task.Delay(350);
                                }
                            }
                            // отладочное заполнение полей: --fill=poolWho:test-ui
                            string fillArg = Program.ArgOf(Environment.GetCommandLineArgs(), "--fill=");
                            if (fillArg.Length > 0)
                            {
                                foreach (string pair in fillArg.Split(';'))
                                {
                                    int colon = pair.IndexOf(':');
                                    if (colon <= 0) continue;
                                    string fid = pair.Substring(0, colon), fval = pair.Substring(colon + 1);
                                    await web.CoreWebView2.ExecuteScriptAsync(
                                        "(() => { const e = document.getElementById(" + Program.QuoteJs(fid) + "); " +
                                        "if (!e) return 'нет поля'; e.value = " + Program.QuoteJs(fval) + "; return 'ok'; })()");
                                }
                                Program.Log("debug fill: " + fillArg);
                            }
                            // отладочный клик по селектору: veil.exe --click=[data-action=settings]
                            string clickSel = Program.ArgOf(Environment.GetCommandLineArgs(), "--click=");
                            if (clickSel.Length > 0)
                            {
                                Program.Log("debug click: " + clickSel);
                                await web.CoreWebView2.ExecuteScriptAsync(
                                    "(() => { const el = document.querySelector(" + Program.QuoteJs(clickSel) + "); if (!el) return 'нет элемента'; el.click(); return 'ok'; })()");
                            // отладочный eval: veil.exe --eval=document.title
                            string evalJs = Program.ArgOf(Environment.GetCommandLineArgs(), "--eval=");
                            if (evalJs.Length > 0)
                            {
                                string res = await web.CoreWebView2.ExecuteScriptAsync(evalJs);
                                Program.Log("eval: " + (res != null && res.Length > 600 ? res.Substring(0, 600) : res));
                            }
                            }
                        }
                        catch (Exception ex) { Program.Log("probe fail: " + ex.Message); }
                    };
                    probeTimer.Start();
                    Program.Log("step: navigate done");
            StartSubRefresh();                     // подписки: сразу и потом раз в 6 часов
            zapList = Zapret.Strategies();
            zapResults = Zapret.LoadResults();
            Zapret.StopStale();
            ThreadPool.QueueUserWorkItem(delegate {
                try
                {
                    using (var hc = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(12) })
                    {
                        Program.Log("app update: манифест " + Program.ManifestUrl);
                        string json = hc.GetStringAsync(Program.ManifestUrl).GetAwaiter().GetResult();
                        System.Text.RegularExpressions.Match mv = System.Text.RegularExpressions.Regex.Match(json, "\"version\"\\s*:\\s*\"([^\"]+)\"");
                        System.Text.RegularExpressions.Match mu = System.Text.RegularExpressions.Regex.Match(json, "\"url\"\\s*:\\s*\"([^\"]+)\"");
                        System.Text.RegularExpressions.Match ms = System.Text.RegularExpressions.Regex.Match(json, "\"sha256\"\\s*:\\s*\"([a-fA-F0-9]{64})\"");
                        if (mv.Success) appLatest = mv.Groups[1].Value;
                        // дельта-обновления: "patch_0.6.8": "<url>" — качаем только разницу
                        System.Text.RegularExpressions.Match mp = System.Text.RegularExpressions.Regex.Match(json,
                            "\"patch_" + System.Text.RegularExpressions.Regex.Escape(Program.AppVersion) + "\"\\s*:\\s*\"([^\"]+)\"");
                        appPatch = mp.Success ? mp.Groups[1].Value : "";
                        if (mu.Success) appUrl = mu.Groups[1].Value;
                        if (ms.Success) appSha = ms.Groups[1].Value.ToLowerInvariant();
                        if (appLatest.Length > 0 && Zapret.IsNewer(appLatest, Program.AppVersion))
                        {
                            toastOk = true;
                            toastText = "Доступна версия veil " + appLatest;
                            toastSeq++;
                            Program.Log("app update: доступна " + appLatest + " (стоит " + Program.AppVersion + ")");
                        }
                        PushSafe();
                    }
                }
                catch (Exception ex) { Program.Log("app update check: " + ex.Message); }
            });

            ThreadPool.QueueUserWorkItem(delegate {
                try
                {
                    if (!Zapret.Installed) return;
                    Zapret.Release rel = Zapret.Latest();
                    zapLatest = rel.Version;
                    if (Zapret.IsNewer(rel.Version, Zapret.Version))
                        Program.Log("zapret: доступна версия " + rel.Version + " (стоит " + Zapret.Version + ")");
                    else
                        Program.Log("zapret: версия " + Zapret.Version + " — последняя");
                    PushSafe();
                }
                catch (Exception ex) { Program.Log("zapret version check: " + ex.Message); }
            });

            // Сторож запрета: пока он включён, раз в минуту проверяем, что YouTube
            // реально открывается. Перестал — подбираем рабочую стратегию заново.
            zapWatch = new System.Windows.Forms.Timer();
            zapWatch.Interval = 60000;
            zapWatch.Tick += delegate
            {
                if (zapBusy || !autoZap) return;
                if (Settings.Tun && (core.State == "connected" || core.State == "connecting")) return;   // TUN и запрет несовместимы
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        if (!Zapret.IsRunning)
                        {
                            // winws мог осиротеть (proc потерян, pid=0), но desync ещё
                            // работает. Если проба проходит и winws одиночный — присваиваем
                            // его, а не плодим ошибки «ни одна стратегия» каждую минуту.
                            if (Zapret.QuickOk() && Zapret.AdoptRunning())
                            {
                                zapFails = 0;
                                zapStatus = "Запрет включён · " + Zapret.RunningStrategy;
                                Program.Log("zapret watchdog: присвоен работающий winws");
                                PushSafe();
                                return;
                            }
                            zapStatus = "Запрет отвалился — поднимаю заново…"; PushSafe();
                            string id = Zapret.StartBest();
                            zapStatus = "Запрет включён · " + id;
                            zapFails = 0;
                            PushSafe();
                            return;
                        }
                        if (Zapret.QuickOk()) { zapFails = 0; return; }
                        zapFails++;
                        if (zapFails < 2) return;
                        zapFails = 0;
                        zapStatus = "Стратегия перестала работать — подбираю другую…"; PushSafe();
                        string best = Zapret.StartBest();
                        zapStatus = "Переключился на " + best;
                        Program.Log("zapret watchdog: переключение на " + best);
                    }
                    catch (Exception ex) { zapStatus = "Сторож: " + ex.Message; Program.Log("zapret watchdog: " + ex); }
                    PushSafe();
                });
            };
            zapWatch.Start();
            string zapElevate = Program.ArgOf(Environment.GetCommandLineArgs(), "--zap-elevate=");
            if (zapElevate.Length > 0)
            {
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        Zapret.Start(zapElevate);
                        Zapret.StateSet("strategy", zapElevate);
                        autoZap = true;
                        zapStatus = "Запрет включён · " + zapElevate;
                        Program.Log("zapret elevate-start: " + zapElevate);
                    }
                    catch (Exception ex) { zapStatus = "Запрет не запустился: " + ex.Message; Program.Log("zapret elevate-start: " + ex); }
                    PushSafe();
                });
            }
            if (Zapret.Autoconnect && Zapret.Installed && !string.IsNullOrEmpty(Zapret.SelectedStrategy))
            {
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        Zapret.Start(Zapret.SelectedStrategy);
                        autoZap = true;
                        zapStatus = "Запрет включён · " + Zapret.SelectedStrategy;
                        Program.Log("zapret autoconnect: " + Zapret.SelectedStrategy);
                    }
                    catch (Exception ex) { zapStatus = "Автозапуск запрета не удался: " + ex.Message; Program.Log("zapret autoconnect: " + ex); }
                    PushSafe();
                });
            }

                    bool pasteKey = false;
                    foreach (string a0 in Environment.GetCommandLineArgs()) if (a0 == "--paste-key") pasteKey = true;
                    if (pasteKey)
                    {
                        try { AddKeyFromText(Clipboard.ContainsText() ? Clipboard.GetText() : ""); }
                        catch (Exception ex) { Program.Log("paste-key: " + ex.Message); }
                    }

                    if (autoConnect)
                    {
                        System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                        t.Interval = 700;
                        t.Tick += delegate
                        {
                            t.Stop();
                            ThreadPool.QueueUserWorkItem(delegate { core.OpenTunnel(); BeginInvoke(new MethodInvoker(Push)); });
                        };
                        t.Start();
                    }
                }
                catch (Exception ex)
                {
                    Program.Log("webview: " + ex);
                    MessageBox.Show("WebView2 не запустился:\n" + ex.Message, "veil");
                    Close();
                }
            };

            FormClosing += delegate { core.Kill(); KillSwitch.Disengage(); };

            timer.Interval = 1000;
            timer.Tick += delegate { core.Tick(); if (ready) PushSafe(); };
            timer.Start();
        }

        static string ExtractUiFile(string name, string dst)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string res = null;
            foreach (string n in asm.GetManifestResourceNames())
                if (n.EndsWith(name, StringComparison.OrdinalIgnoreCase)) { res = n; break; }
            if (res == null) return "";
            using (Stream s = asm.GetManifestResourceStream(res))
            {
                if (!(File.Exists(dst) && new FileInfo(dst).Length == s.Length))
                    using (FileStream f = File.Create(dst)) s.CopyTo(f);
            }
            return dst;
        }

        // Одно поле ввода: если это существующий файл — ключ, иначе пароль.
        // Пустые host/user/secret подставляются из сохранённых данных.
        SshTarget MakeTarget(string host, string port, string user, string secret)
        {
            host = (host ?? "").Trim();
            user = (user ?? "").Trim();
            secret = (secret ?? "").Trim();
            if (host.Length == 0) host = SshCreds.Host;
            if (user.Length == 0) user = SshCreds.User.Length > 0 ? SshCreds.User : "root";
            if (secret.Length == 0) secret = SshCreds.Secret;

            var t = new SshTarget { Host = host, Port = IntOr(port, SshCreds.Port > 0 ? SshCreds.Port : 22), User = user };
            bool looksPath = secret.Contains("\\") || secret.Contains("/");
            if (looksPath && !File.Exists(secret) && File.Exists(secret.Replace("\\\\", "\\")))
                secret = secret.Replace("\\\\", "\\");          // путь из старой версии с двойными слэшами
            if (looksPath && File.Exists(secret)) t.KeyPath = secret;
            else t.Password = secret;
            return t;
        }

        void RememberSsh(SshTarget t, string secret)
        {
            if (t == null || t.Host.Length == 0) return;
            SshCreds.Host = t.Host; SshCreds.User = t.User; SshCreds.Port = t.Port;
            SshCreds.Secret = t.KeyPath.Length > 0 ? t.KeyPath : (secret ?? "");
            SshCreds.Save();
        }

        void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string raw = e.WebMessageAsJson;
            string cmd = Json(raw, "cmd");
            Program.Log("msg: " + raw);
            if (cmd == "ready") { ready = true; PushSafe(); return; }
            if (cmd == "connect")
            {
                if (TryElevateForTun()) return;
                if (core.State == "connected") { core.Kill(); KillSwitch.Disengage(); }
                else if (core.State != "connecting") ThreadPool.QueueUserWorkItem(delegate { core.OpenTunnel(); BeginInvoke(new MethodInvoker(Push)); });
            }
            else if (cmd == "disconnect") { core.Kill(); KillSwitch.Disengage(); }
            else if (cmd == "select")
            {
                string id = Json(raw, "id");
                for (int i = 0; i < core.Profiles.Count; i++)
                    if (core.Profiles[i].Server == id) core.Selected = i;
                if (core.State == "connected") { core.Kill(); ThreadPool.QueueUserWorkItem(delegate { core.OpenTunnel(); BeginInvoke(new MethodInvoker(Push)); }); }
            }
            else if (cmd == "fav") { }
            else if (cmd == "key-paste")
            {
                string txt = "";
                try { if (Clipboard.ContainsText()) txt = Clipboard.GetText(); } catch { }
                AddKeyFromText(txt);
            }
            else if (cmd == "key-add") { AddKeyFromText(Json(raw, "key")); }
            else if (cmd == "onboard") { Settings.Onboarded = true; Settings.Save(); PushSafe(); }
            else if (cmd == "srv-install")
            {
                srvTarget = MakeTarget(Json(raw, "host"), Json(raw, "port"), Json(raw, "user"), Json(raw, "secret"));
                if (srvTarget.Host.Length == 0) { srvStatus = "Укажи сервер"; PushSafe(); return; }
                string domain = Json(raw, "domain").Trim();
                srvHost = srvTarget.Host; srvUser = srvTarget.User;
                srvEnteredSecret = (Json(raw, "secret") ?? "").Trim();
                srvBusy = true; srvStatus = "Устанавливаю…"; srvKeys.Clear(); PushSafe();
                ThreadPool.QueueUserWorkItem(delegate { DoInstall(domain); });
            }
            else if (cmd == "srv-connect")
            {
                srvTarget = MakeTarget(Json(raw, "host"), Json(raw, "port"), Json(raw, "user"), Json(raw, "secret"));
                if (srvTarget.Host.Length == 0) { srvStatus = "Укажи сервер"; PushSafe(); return; }
                srvHost = srvTarget.Host; srvUser = srvTarget.User;
                string srvDomain = Json(raw, "domain").Trim();
                srvEnteredSecret = (Json(raw, "secret") ?? "").Trim();
                srvBusy = true; srvStatus = "Соединяюсь по SSH…"; PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        using (SshClient sc = ServerSetup.Connect(srvTarget))
                        {
                            srvStatus = "Проверяю, установлен ли сервер…"; PushSafe();
                            srvInstalled = ServerSetup.Installed(sc);

                            if (!srvInstalled)
                            {
                                // ставим сами: бинарник, сертификат, юнит, первый ключ
                                srvBusy = true; PushSafe();
                                DoInstall(srvDomain);
                                return;
                            }

                            srvKeys = ServerSetup.Keys(sc);
                            srvPin = ServerSetup.Pin(sc);
                            RememberSsh(srvTarget, srvEnteredSecret);
                            srvStatus = "Подключено · ключей: " + srvKeys.Count + " · данные сохранены";
                        }
                    }
                    catch (Exception ex) { srvStatus = SshError(ex); }
                    srvBusy = false; PushSafe();
                });
            }
            else if (cmd == "profile-del")
            {
                string id = Json(raw, "id") ?? "";
                int idx = core.Profiles.FindIndex(x => string.Equals(x.Server, id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    core.Profiles.RemoveAt(idx);
                    if (core.Selected >= core.Profiles.Count) core.Selected = Math.Max(0, core.Profiles.Count - 1);
                    Store.Save(core.Profiles);
                    keyMsg = "Удалён: " + id;
                    if (core.State == "connected" && core.Current == null) core.Kill();
                }
                else keyMsg = "Такого сервера уже нет";
                PushSafe();
            }
            else if (cmd == "sub-refresh")
            {
                ThreadPool.QueueUserWorkItem(delegate {
                    int added, dropped;
                    string err = Subs.Refresh(core.Profiles, out added, out dropped);
                    Store.Save(core.Profiles);
                    Program.Log("subs manual: +" + added + " -" + dropped + " " + err);
                    bool ok = string.IsNullOrEmpty(err);
                    toastOk = ok;
                    toastText = ok
                        ? "Подписка обновлена" + ((added + dropped) > 0 ? " · +" + added + " −" + dropped : " · без изменений")
                        : "Не обновилась: " + err;
                    toastSeq++;
                    PushSafe();
                });
            }
            else if (cmd == "zap-install")
            {
                if (zapBusy) return;
                zapBusy = true; zapStatus = "Проверяю релиз…"; PushSafe();
                bool force = (Json(raw, "force") ?? "") == "true";
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        zapStatus = "Проверяю версию…"; PushSafe();
                        Zapret.Release rel = Zapret.Latest();
                        zapLatest = rel.Version;
                        if (Zapret.Installed && !force && !Zapret.IsNewer(rel.Version, Zapret.Version))
                        {
                            zapStatus = "Уже последняя версия " + Zapret.Version;
                            zapBusy = false;
                            PushSafe();
                            return;
                        }
                        string v = Zapret.Install(delegate(string what) { zapStatus = what; PushSafe(); });
                        zapStatus = "Установлено " + v;
                        zapList = Zapret.Strategies();
                        zapResults.Clear();
                    }
                    catch (Exception ex) { zapStatus = "Ошибка установки: " + ex.Message; Program.Log("zapret install: " + ex); }
                    zapBusy = false;
                    PushSafe();
                });
            }
            else if (cmd == "zap-refresh")
            {
                zapList = Zapret.Strategies();
                PushSafe();
            }
            else if (cmd == "zap-toggle")
            {
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        if (Zapret.IsRunning)
                        {
                            Zapret.Stop();
                            zapStatus = "Запрет выключен";
                        }
                        else if (Settings.Tun && (core.State == "connected" || core.State == "connecting"))
                        {
                            zapStatus = "Пока туннель в TUN-режиме, запрет не запускается: выключи TUN или отключись";
                            autoZap = false;
                            PushSafe();
                            return;
                        }
                        else
                        {
                            string id = Json(raw, "id");
                            if (string.IsNullOrEmpty(id) && Zapret.StateGet("autostrategy") != "0")
                            {
                                zapStatus = "Подбираю рабочую стратегию…"; PushSafe();
                                id = Zapret.StartBest();
                                Zapret.StateSet("strategy", id);
                                autoZap = true;
                                zapStatus = "Запрет включён · " + id;
                                PushSafe();
                                return;
                            }
                            if (string.IsNullOrEmpty(id)) id = Zapret.SelectedStrategy;
                            if (string.IsNullOrEmpty(id) && zapList.Count > 0) id = zapList[0].Id;
                            if (string.IsNullOrEmpty(id)) throw new InvalidOperationException("нет стратегий — сначала установи");
                            if (!IsAdmin() && !Program.NoElevate)
                            {
                                zapStatus = "Нужны права администратора — перезапускаю приложение";
                                PushSafe();
                                if (TryElevateForZapret(id)) return;
                            }
                            zapStatus = "Запускаю " + id + "…"; PushSafe();
                            Zapret.Start(id);
                            Zapret.StateSet("strategy", id);
                            autoZap = true;
                            zapStatus = "Запрет включён · " + id;
                        }
                    }
                    catch (Exception ex) { zapStatus = "Ошибка: " + ex.Message; Program.Log("zapret toggle: " + ex); }
                    autoZap = Zapret.IsRunning;
                    PushSafe();
                });
            }
            else if (cmd == "zap-autostrategy")
            {
                bool on = Zapret.StateGet("autostrategy") != "0";
                Zapret.StateSet("autostrategy", on ? "0" : "1");
                zapStatus = on ? "Авто-подбор выключен" : "Авто-подбор включён";
                PushSafe();
            }
            else if (cmd == "zap-select")
            {
                string id = Json(raw, "id") ?? "";
                Zapret.StateSet("strategy", id);
                zapStatus = "Выбрана " + id;
                PushSafe();
            }
            else if (cmd == "app-update")
            {
                if (appUpdating) return;
                appUpdating = true;
                string url = appUrl, sha = appSha;
                if (url.Length == 0)
                {
                    url = "https://github.com/Wanshengg/veil/releases/latest/download/veil.exe";
                }
                Toast(appPatch.Length > 0 ? "Обновление " + appLatest + " — качаю дельту…" : "Скачиваю обновление " + appLatest + "…", true);
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        string dir = Path.Combine(Engine.Dir, "update");
                        Directory.CreateDirectory(dir);
                        string fresh = Path.Combine(dir, "veil-new.exe");
                        string self0 = System.Reflection.Assembly.GetExecutingAssembly().Location;
                        string patchUrl = appPatch;

                        if (patchUrl.Length > 0)
                        {
                            // дельта: скачиваем несколько сотен килобайт вместо 27 МБ
                            string pf = Path.Combine(dir, "patch.zst");
                            using (var hc = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(2) })
                            using (var s = hc.GetStreamAsync(patchUrl).GetAwaiter().GetResult())
                            using (var f = File.Create(pf)) s.CopyTo(f);

                            string zstd = Path.Combine(Engine.Dir, "zstd.exe");
                            if (!File.Exists(zstd)) { Engine.ExtractClient(); }
                            if (!File.Exists(zstd)) throw new InvalidOperationException("нет zstd.exe для дельты");

                            var psi = new ProcessStartInfo(zstd,
                                "-q -f -d --patch-from=\"" + self0 + "\" \"" + pf + "\" -o \"" + fresh + "\"")
                            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true };
                            using (Process pz = Process.Start(psi))
                            {
                                string err = pz.StandardError.ReadToEnd();
                                pz.WaitForExit();
                                if (pz.ExitCode != 0 || !File.Exists(fresh))
                                    throw new InvalidOperationException("дельта не применилась: " + err.Trim());
                            }
                            Program.Log("app update: дельта применена из " + Path.GetFileName(pf));
                        }
                        else
                        {
                            using (var hc = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(5) })
                            using (var s = hc.GetStreamAsync(url).GetAwaiter().GetResult())
                            using (var f = File.Create(fresh)) s.CopyTo(f);
                        }

                        string got;
                        using (var h2 = System.Security.Cryptography.SHA256.Create())
                        using (var fs = File.OpenRead(fresh))
                            got = BitConverter.ToString(h2.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();

                        // fail-closed: без корректного SHA-256 из манифеста обновление запрещено
                        string verdict = Program.ShaCheck(sha, got);
                        if (verdict != "ok")
                        {
                            try { File.Delete(fresh); } catch { }
                            throw new InvalidOperationException("SHA-256: " + verdict + " — обновление отменено (fail-closed)");
                        }

                        string self = System.Reflection.Assembly.GetExecutingAssembly().Location;
                        string cmdFile = Path.Combine(dir, "apply.cmd");
                        // TOCTOU: повторно проверяем sha прямо перед заменой (certutil), иначе не копируем
                        File.WriteAllText(cmdFile,
                            "@echo off\r\n" +
                            ":wait\r\n" +
                            "tasklist /fi \"imagename eq veil.exe\" 2>nul | find /i \"veil.exe\" >nul && (timeout /t 1 /nobreak >nul & goto wait)\r\n" +
                            "certutil -hashfile \"" + fresh + "\" SHA256 | findstr /i \"" + sha + "\" >nul || (del \"" + fresh + "\" & del \"%~f0\" & exit /b 1)\r\n" +
                            "copy /y \"" + self + "\" \"" + self + ".bak\" >nul\r\n" +
                            "copy /y \"" + fresh + "\" \"" + self + "\" >nul\r\n" +
                            "start \"\" \"" + self + "\"\r\n" +
                            "del \"%~f0\"\r\n", new UTF8Encoding(false));

                        Toast("Обновление готово — перезапускаюсь", true);
                        Program.Log("app update: скачано, запускаю apply.cmd");
                        Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + cmdFile + "\"") { CreateNoWindow = true, UseShellExecute = false });
                        Thread.Sleep(400);
                        Application.Exit();
                    }
                    catch (Exception ex)
                    {
                        Program.Log("app update: " + ex);
                        Toast("Обновление не удалось: " + ex.Message, false);
                        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                    }
                    finally { appUpdating = false; PushSafe(); }
                });
            }
            else if (cmd == "open-url")
            {
                string u = Json(raw, "url") ?? "";
                try { if (u.StartsWith("http")) Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); }
                catch (Exception ex) { Program.Log("open-url: " + ex.Message); }
            }
            else if (cmd == "zap-autoconnect")
            {
                Zapret.StateSet("autoconnect", Zapret.Autoconnect ? "0" : "1");
                PushSafe();
            }
            else if (cmd == "zap-check")
            {
                if (zapBusy) return;
                zapBusy = true; zapResults.Clear(); zapStatus = "Проверяю стратегии…"; PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        bool wasRunning = Zapret.IsRunning;
                        string prev = Zapret.SelectedStrategy;
                        List<Zapret.Result> res = Zapret.CheckAll(delegate(Zapret.Strategy s, int i, int n) {
                            zapProgress = (i + 1) + " из " + n + " · " + s.Name;
                            zapStatus = zapProgress;
                            PushSafe();
                        });
                        foreach (Zapret.Result r in res)
                        {
                            zapResults[r.Id] = r;
                            Program.Log("zapret check: " + r.Id +
                                " · youtube " + r.Youtube.Desc +
                                " · discord " + r.Discord.Desc +
                                " · icmp " + r.PingMs + " мс " + r.PingPassed + "/" + r.PingTotal +
                                " · проверок " + r.ChecksOk + "/" + r.ChecksTotal +
                                " · " + r.Status);
                        }
                        Zapret.Result best = Zapret.Best(res);
                        int okCount = res.FindAll(x => x.Ok).Count;
                        Zapret.SaveResults(zapResults);
                        zapStatus = "Работают " + okCount + " из " + res.Count + (best != null ? " · лучшая: " + best.Name : "");
                        if (best != null)
                        {
                            Zapret.StateSet("strategy", best.Id);
                            if (wasRunning || !string.IsNullOrEmpty(prev)) { Zapret.Start(best.Id); autoZap = true; zapStatus += " · включена"; }
                        }
                    }
                    catch (Exception ex) { zapStatus = "Ошибка проверки: " + ex.Message; Program.Log("zapret check: " + ex); }
                    zapBusy = false; zapProgress = "";
                    PushSafe();
                });
            }
            else if (cmd == "clip-write")
            {
                try { System.Windows.Forms.Clipboard.SetText(Json(raw, "text") ?? ""); }
                catch (Exception ex) { Program.Log("clip-write: " + ex.Message); }
            }
            else if (cmd == "pool-add")
            {
                PoolHost h = new PoolHost
                {
                    Label = Json(raw, "label") ?? "",
                    Host = Json(raw, "host") ?? "",
                    Port = IntOr(Json(raw, "port"), 22),
                    User = string.IsNullOrEmpty(Json(raw, "user")) ? "root" : Json(raw, "user"),
                    Secret = Json(raw, "secret") ?? "",
                    IsPublisher = (Json(raw, "publisher") ?? "") == "true",
                    Role = Json(raw, "role") ?? ""
                };
                if (h.Host.Length == 0) { poolKeyMsg = "Укажи адрес сервера"; PushSafe(); return; }
                if (h.IsPublisher)
                    foreach (PoolHost x in poolHosts) x.IsPublisher = false;
                PoolRegistry.Add(h);
                poolHosts = PoolRegistry.Load();
                poolKeyMsg = "В подписку добавлен: " + (h.Label.Length > 0 ? h.Label : h.Host);
                PushSafe();
            }
            else if (cmd == "pool-del")
            {
                string host = Json(raw, "host") ?? "";
                List<PoolHost> list = PoolRegistry.Load();
                int n = list.RemoveAll(x => string.Equals(x.Host, host, StringComparison.OrdinalIgnoreCase));
                PoolRegistry.Save(list);
                poolHosts = list;
                poolKeyMsg = n > 0 ? "Удалён из подписки: " + host : "Такого сервера нет";
                PushSafe();
            }
            else if (cmd == "cascade-build")
            {
                string ruHost = Json(raw, "ruHost") ?? "", ruUser0 = Json(raw, "ruUser") ?? "";
                string fHost = Json(raw, "fHost") ?? "", fUser0 = Json(raw, "fUser") ?? "";
                if (ruHost.Length == 0 || fHost.Length == 0) { cascadeResult = "Нужны оба сервера: РУ и зарубежный"; PushSafe(); return; }
                PoolHost ru = MakeHost(ruHost, Json(raw, "ruPort"), ruUser0, Json(raw, "ruSecret"), "РУ-выход", true, "ru");
                string ruDomain = Json(raw, "ruDomain") ?? "";
                PoolHost foreign = MakeHost(fHost, Json(raw, "fPort"), fUser0, Json(raw, "fSecret"),
                                            Json(raw, "fCountry") ?? fHost, false, "");
                string fDomain = Json(raw, "fDomain") ?? "";
                string fCc = (Json(raw, "fCc") ?? "").ToUpperInvariant();
                string fCountry = Json(raw, "fCountry") ?? "";

                cascadeBusy = true; cascadeStep = "Готовлю серверы…"; cascadeResult = ""; poolIssuedKey = "";
                PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        Cascade.Out r = Cascade.Build(ru, ruDomain, foreign, fDomain, fCc, fCountry,
                            delegate(string target, string domain, string what)
                            {
                                string[] t = target.Split('|');
                                SshTarget st = MakeTarget(t[0], t[1], t[2], t[3]);
                                cascadeStep = "Сервер «" + what + "»: проверяю установку…"; PushSafe();
                                using (SshClient sc = ServerSetup.Connect(st, 25))
                                {
                                    if (!ServerSetup.Installed(sc))
                                    {
                                        cascadeStep = "Сервер «" + what + "»: устанавливаю veil…"; PushSafe();
                                        byte[] bin = ReadResource("veil-server-linux");
                                        string boot = Encoding.UTF8.GetString(ReadResource("bootstrap.sh"));
                                        string kl;
                                        string lg = ServerSetup.Install(sc, bin, boot, domain, "", out kl);
                                        Program.Log("cascade install (" + what + "):\n" + (lg.Length > 3000 ? lg.Substring(lg.Length - 3000) : lg));
                                        if (kl.Length == 0) return "";
                                    }
                                    cascadeStep = "Сервер «" + what + "»: читаю ключ…"; PushSafe();
                                    return ServerSetup.DefaultPsk(sc);
                                }
                            }, "");

                        cascadeResult = r.Log;
                        poolIssuedKey = r.Ok ? r.Key : "";
                        if (r.Ok)
                        {
                            PoolRegistry.Add(ru);
                            PoolRegistry.Add(foreign);
                            poolHosts = PoolRegistry.Load();
                            // список сразу доступен и на будущее
                            string dir = Path.Combine(Engine.Dir, "pool_url.txt");
                            File.WriteAllText(dir, r.PoolUrl + "/" + r.Blob);
                        }
                        cascadeStep = r.Ok ? "Готово" : "Ошибка";
                        Program.Log("cascade: " + r.Log.Replace("\n", " | "));
                    }
                    catch (Exception ex) { cascadeResult = "Ошибка: " + ex.Message; cascadeStep = "Ошибка"; }
                    cascadeBusy = false;
                    PushSafe();
                });
            }
            else if (cmd == "pool-keys")
            {
                if (poolNamesBusy) return;
                List<PoolHost> hosts = poolHosts;
                PoolHost pub2 = hosts.Find(x => x.IsPublisher);
                poolNamesBusy = true; PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        string log;
                        List<string> names = PoolIssue.NamesOnServers(hosts, pub2, "", out log);
                        poolNames = names;
                        Program.Log("pool-keys: " + names.Count + " шт. | " + log.Replace("\n", " | "));
                        poolKeyMsg = names.Count == 0 ? "На серверах нет отдельных ключей (только default)" : "";
                    }
                    catch (Exception ex) { poolKeyMsg = "Ошибка чтения ключей: " + ex.Message; }
                    poolNamesBusy = false;
                    PushSafe();
                });
            }
            else if (cmd == "pool-revoke")
            {
                string who = Json(raw, "name") ?? "";
                if (who.Trim().Length == 0) { poolKeyMsg = "Нужно имя ключа"; PushSafe(); return; }
                List<PoolHost> hosts = poolHosts;
                PoolHost pub3 = hosts.Find(x => x.IsPublisher);
                poolKeyMsg = "Отзываю «" + who + "»…"; poolIssuedKey = ""; PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        PoolIssue.Result r = PoolIssue.Revoke(who, hosts, pub3, "");
                        Program.Log("pool-revoke: " + r.Log.Replace("\n", " | "));
                        poolKeyMsg = r.Ok ? "Ключ «" + who + "» отозван на всех серверах." : r.Log;
                        if (r.Ok)
                        {
                            poolNames.RemoveAll(x => x == PoolIssue.Normalize(who));
                            poolNames.RemoveAll(x => string.Equals(x, who, StringComparison.OrdinalIgnoreCase));
                        }
                    }
                    catch (Exception ex) { poolKeyMsg = "Ошибка отзыва: " + ex.Message; }
                    PushSafe();
                });
            }
            else if (cmd == "pool-issue-one")
            {
                string who = Json(raw, "name") ?? "";
                if (who.Trim().Length == 0) { poolKeyMsg = "Впиши имя человека"; PushSafe(); return; }
                PoolHost ru = poolHosts.Find(x => x.Role == "ru" && !x.IsPublisher);
                if (ru == null) { poolKeyMsg = "Нет РУ-сервера: отметь его в «Создать новый сервер»"; PushSafe(); return; }

                Profile cur2 = core.Profiles.Find(x => x.Sub.Length > 0) ?? core.Current;
                KeyInfo ki2 = cur2 != null ? KeyInfo.Parse(cur2.Key) : null;
                if (ki2 == null || ki2.Sub.Length == 0) { poolKeyMsg = "Нет ключа подписки: сначала добавь свой"; PushSafe(); return; }
                string subUrl2 = ki2.Subs.Length > 0 ? ki2.Subs[0] : ki2.Sub;

                List<PoolHost> hosts2 = poolHosts;
                poolKeyMsg = "Выдаю ключ…"; poolIssuedKey = ""; PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        string used; PoolDoc doc = PoolClient.Fetch(new[] { subUrl2 }, ki2.Psk, ki2.Pin, ki2.Pk, out used);
                        PoolServer ruEntry = doc.Servers.Find(s => string.Equals(s.Cc, "RU", StringComparison.OrdinalIgnoreCase))
                                             ?? doc.Servers.Find(s => s.Host.IndexOf(ru.Host, StringComparison.Ordinal) >= 0);
                        if (ruEntry == null) { poolKeyMsg = "В пуле нет РУ-сервера"; PushSafe(); return; }
                        string endpoint = ruEntry.Host + ":" + (ruEntry.Ports.Count > 0 ? ruEntry.Ports[0].ToString() : "8443");
                        string pskNew = PoolIssue.NewPsk();
                        PoolIssue.Result r = PoolIssue.IssueOne(who, pskNew, ru, endpoint, ruEntry.Sni, "");
                        poolIssuedKey = r.Ok ? r.Key : "";
                        poolKeyMsg = r.Ok ? "Ключ на РУ-сервер выдан: " + who : r.Log;
                        Program.Log("pool-issue-one(ui): " + r.Log.Replace("\n", " | "));
                        if (r.Ok) poolNames = PoolIssue.NamesOnServers(hosts2, hosts2.Find(x => x.IsPublisher), "", out used);
                    }
                    catch (Exception ex) { poolKeyMsg = "Ошибка: " + ex.Message; }
                    PushSafe();
                });
            }
            else if (cmd == "pool-issue")
            {
                string who = Json(raw, "name") ?? "";
                if (who.Trim().Length == 0) { poolKeyMsg = "Впиши имя человека"; PushSafe(); return; }
                if (poolHosts.Count == 0) { poolKeyMsg = "Сначала добавь серверы подписки"; PushSafe(); return; }
                PoolHost pub = poolHosts.Find(x => x.IsPublisher);
                if (pub == null) { poolKeyMsg = "Отметь один сервер как раздатчик списка"; PushSafe(); return; }
                if (!PoolIssue.HasSignKey) { poolKeyMsg = "Нет ключа подписи пула"; PushSafe(); return; }

                // всё остальное берём из ключа, которым пользуемся сами
                Profile cur = core.Profiles.Find(x => x.Sub.Length > 0) ?? core.Current;
                KeyInfo ki = cur != null ? KeyInfo.Parse(cur.Key) : null;
                if (ki == null || ki.Sub.Length == 0) { poolKeyMsg = "Нет ключа подписки: сначала добавь свой"; PushSafe(); return; }

                string subUrl = ki.Subs.Length > 0 ? ki.Subs[0] : ki.Sub;
                string baseUrl = subUrl.Substring(0, subUrl.LastIndexOf('/'));
                string seedSni = ki.Sni, seed = ki.Seed;
                string mainPsk = ki.Psk;

                poolKeyMsg = "Выдаю ключ…"; poolIssuedKey = ""; PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        string used;
                        PoolDoc doc = PoolClient.Fetch(new[] { subUrl }, mainPsk, ki.Pin, ki.Pk, out used);
                        string json = PoolJson.Write(doc);
                        string pskNew = PoolIssue.NewPsk();
                        PoolIssue.Result r = PoolIssue.Issue(who, pskNew, poolHosts, pub, baseUrl, json, seed, seedSni, "");
                        poolIssuedKey = r.Ok ? r.Key : "";
                        poolKeyMsg = r.Ok ? "Ключ выдан: " + who + ". Отправь строку человеку." : r.Log;
                        Program.Log("pool-issue(ui): " + r.Log.Replace("\n", " | "));
                    }
                    catch (Exception ex) { poolKeyMsg = "Ошибка: " + ex.Message; }
                    PushSafe();
                });
            }
            else if (cmd == "srv-forget")
            {
                SshCreds.Clear();
                srvTarget = null; srvKeys.Clear(); srvHost = ""; srvUser = "";
                srvStatus = "Данные SSH забыты";
                PushSafe();
            }
            else if (cmd == "srv-keys")
            {
                if (srvTarget == null) { srvStatus = "Сначала подключись к серверу"; PushSafe(); return; }
                srvBusy = true; srvStatus = "Читаю ключи…"; PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        using (SshClient sc = ServerSetup.Connect(srvTarget))
                        {
                            srvKeys = ServerSetup.Keys(sc);
                            srvStatus = "Ключей на сервере: " + srvKeys.Count;
                        }
                    }
                    catch (Exception ex) { srvStatus = SshError(ex); }
                    srvBusy = false; PushSafe();
                });
            }
            else if (cmd == "srv-issue")
            {
                if (srvTarget == null) { srvStatus = "Сначала подключись к серверу"; PushSafe(); return; }
                string who = Json(raw, "name").Trim();
                srvBusy = true; srvStatus = "Выдаю ключ…"; PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        using (SshClient sc = ServerSetup.Connect(srvTarget))
                        {
                            string cn = ServerSetup.CertName(sc);
                            string hostForKey = cn.Length > 0 ? cn : HostOf(srvTarget.Host);
                            string key = ServerSetup.Issue(sc, who, hostForKey, PortOf(srvTarget.Host, 443), hostForKey, srvPin);
                            keyMsg = "Ключ для «" + who + "»: " + key;
                            srvKeys = ServerSetup.Keys(sc);
                            srvStatus = "Ключей на сервере: " + srvKeys.Count;
                        }
                    }
                    catch (Exception ex) { srvStatus = SshError(ex); }
                    srvBusy = false; PushSafe();
                });
            }
            else if (cmd == "srv-revoke")
            {
                if (srvTarget == null) { srvStatus = "Сначала подключись к серверу"; PushSafe(); return; }
                string who = Json(raw, "name").Trim();
                srvBusy = true; srvStatus = "Отзываю ключ…"; PushSafe();
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        using (SshClient sc = ServerSetup.Connect(srvTarget))
                        {
                            ServerSetup.Revoke(sc, who);
                            srvKeys = ServerSetup.Keys(sc);
                            srvStatus = "Ключ «" + who + "» отозван";
                        }
                    }
                    catch (Exception ex) { srvStatus = SshError(ex); }
                    srvBusy = false; PushSafe();
                });
            }

            else if (cmd == "app-add")
            {
                using (OpenFileDialog dlg = new OpenFileDialog())
                {
                    dlg.Title = "Выбери приложение";
                    dlg.Filter = "Программы (*.exe)|*.exe";
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        string path = dlg.FileName;
                        bool dup = false;
                        foreach (AppEntry a in apps) if (a.Path == path) dup = true;
                        if (!dup)
                        {
                            AppEntry ent = new AppEntry();
                            ent.Name = Path.GetFileNameWithoutExtension(path);
                            ent.Path = path;
                            ent.On = true;
                            apps.Add(ent);
                            Apps.Save(apps);
                        }
                    }
                }
            }
            else if (cmd == "app-toggle")
            {
                string path = Json(raw, "path");
                foreach (AppEntry a in apps) if (a.Path == path) a.On = !a.On;
                Apps.Save(apps);
            }
            else if (cmd == "app-del")
            {
                string path = Json(raw, "path");
                apps.RemoveAll(delegate(AppEntry a) { return a.Path == path; });
                Apps.Save(apps);
            }
            else if (cmd == "app-run")
            {
                string path = Json(raw, "path");
                foreach (AppEntry a in apps)
                {
                    if (a.Path != path) continue;
                    try
                    {
                        string kind = Apps.Launch(a);
                        Program.Log("launch: " + a.Name + " via proxy (" + kind + ")");
                    }
                    catch (Exception ex) { Program.Log("launch failed: " + ex.Message); }
                }
            }
            else if (cmd == "setting")
            {
                string k = Json(raw, "key"), v = Json(raw, "value") ?? "";
                if (k == "split") { Settings.Split = v == "true"; Settings.Save(); }
                if (k == "killSwitch") { Settings.KillSwitch = v == "true"; Settings.Save(); if (!Settings.KillSwitch) KillSwitch.Disengage(); }
                if (k == "autostart") { Settings.Autostart = v == "true"; Settings.Save(); Settings.ApplyAutostart(); }
                if (k == "dns") { Settings.Dns = v; Settings.Save(); }
                if (k == "theme")
                {
                    Settings.Theme = v;
                    Settings.Save();
                    Program.ForceLightTitleBar(Handle, Settings.ResolveDark() ? 1 : 0);
                }
                if (k == "tun")
                {
                    bool want = v == "true";
                    if (want && !IsAdmin())
                    {
                        MessageBox.Show(this,
                            "TUN-режим создаёт сетевой адаптер и требует прав администратора.\n\n" +
                            "При нажатии «Подключиться» приложение само перезапустится с правами администратора " +
                            "(Windows спросит подтверждение).",
                            "veil", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        Settings.Tun = false;
                    }
                    else Settings.Tun = want;
                    Settings.Save();
                    if (core.State == "connected") { core.Kill(); ThreadPool.QueueUserWorkItem(delegate { core.OpenTunnel(); BeginInvoke(new MethodInvoker(Push)); }); }
                }
            }
            PushSafe();
        }

        static string Json(string s, string key)
        {
            int i = s.IndexOf("\"" + key + "\":", StringComparison.Ordinal);
            if (i < 0) return null;
            i += key.Length + 3;
            if (i >= s.Length) return null;
            if (s[i] == '"')
            {
                int j = s.IndexOf('"', i + 1);
                return j > i ? SshText.Unescape(s.Substring(i + 1, j - i - 1)) : null;
            }
            int k = i;
            while (k < s.Length && ",}]".IndexOf(s[k]) < 0) k++;
            return s.Substring(i, k - i).Trim();
        }

        public static bool IsAdmin()
        {
            try
            {
                System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent();
                System.Security.Principal.WindowsPrincipal p = new System.Security.Principal.WindowsPrincipal(id);
                return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        // Push вызывается и из фоновых потоков — WebView2 требует UI-поток
        // TUN требует прав администратора: перезапускаемся с повышением сами,
        // вместо того чтобы просить пользователя «запусти от админа».
        // Запрет работает через winws.exe, а ему нужны права администратора.
        bool TryElevateForZapret(string strategy)
        {
            if (IsAdmin() || Program.NoElevate) return false;
            try
            {
                string self = System.Reflection.Assembly.GetExecutingAssembly().Location;
                Process.Start(new ProcessStartInfo(self, "--zap-elevate=\"" + strategy + "\"") { UseShellExecute = true, Verb = "runas" });
                Program.Log("elevate: перезапуск с правами администратора (запрет " + strategy + ")");
                Application.Exit();
                return true;
            }
            catch (Exception ex)
            {
                Program.Log("elevate zapret: " + ex.Message);
                zapStatus = "Без прав администратора запрет не запустится";
                PushSafe();
                return false;
            }
        }

        bool TryElevateForTun()
        {
            if (!Settings.Tun || IsAdmin() || Program.NoElevate) return false;
            try
            {
                string self = System.Reflection.Assembly.GetExecutingAssembly().Location;
                Process.Start(new ProcessStartInfo(self, "--connect") { UseShellExecute = true, Verb = "runas" });
                Program.Log("elevate: перезапуск с правами администратора");
                Application.Exit();
                return true;
            }
            catch (Exception ex)
            {
                Program.Log("elevate: " + ex.Message);
                MessageBox.Show(this, "Без прав администратора TUN-режим не поднимется.\n\n" +
                    "Отключи TUN в настройках или разреши повышение прав в окне Windows.",
                    "veil", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        void PushSafe()
        {
            try
            {
                if (!IsHandleCreated) return;
                if (InvokeRequired) BeginInvoke(new MethodInvoker(PushSafe));
                else Push();
            }
            catch (Exception ex) { Program.Log("push-safe: " + ex.Message); }
        }

        void Push()
        {
            if (!ready || web.CoreWebView2 == null) return;
            string s = BuildSnapshot();
            try
            {
                web.CoreWebView2.PostWebMessageAsJson(s);
            }
            catch (Exception ex)
            {
                Program.Log("push failed: " + ex.GetType().Name + ": " + ex.Message);
                Program.Log("snapshot: " + (s.Length > 1500 ? s.Substring(0, 1500) : s));
            }
        }

        string keyMsg = "";

        // ключи только с доменом: адрес по IP больше не принимаем
        void AddKeyFromText(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.IndexOf("veil://", StringComparison.OrdinalIgnoreCase) < 0)
            { keyMsg = "В буфере нет ключа veil://"; PushSafe(); return; }

            KeyInfo ki = KeyInfo.Parse(text);

            // Ключ подписки: один ключ — несколько серверов из пула.
            if (ki != null && ki.IsV2 && ki.Sub.Length > 0)
            {
                keyMsg = "Загружаю список серверов…"; PushSafe();
                string raw = text;
                ThreadPool.QueueUserWorkItem(delegate { AddSubscription(raw); });
                return;
            }

            Profile p = Codec.ToProfile(text);
            if (p == null) { keyMsg = "Ключ не распознан — проверь, что скопирован целиком"; PushSafe(); return; }

            string host = p.Server;
            int colon = host.LastIndexOf(':');
            if (colon > 0) host = host.Substring(0, colon);
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip))
            { keyMsg = "Ключи по IP не поддерживаются — нужен домен"; PushSafe(); return; }

            foreach (Profile x in core.Profiles)
                if (string.Equals(x.Server, p.Server, StringComparison.OrdinalIgnoreCase))
                { keyMsg = "Этот ключ уже добавлен"; PushSafe(); return; }

            core.Profiles.Add(p);
            core.Selected = core.Profiles.Count - 1;
            Store.Save(core.Profiles);
            keyMsg = "Добавлено: " + p.Server;
            PushSafe();
        }

        // Развернуть ключ подписки в профили. Пул недоступен — остаётся seed из ключа.
        void AddSubscription(string rawKey)
        {
            try
            {
                KeyInfo ki = KeyInfo.Parse(rawKey);
                if (ki == null) { keyMsg = "Ключ подписки не распознан"; PushSafe(); return; }

                PoolDoc doc = null;
                string err = "";
                try { string used; doc = PoolClient.Fetch(ki.Subs, ki.Psk, ki.Pin, ki.Pk, out used); }
                catch (Exception ex) { err = ex.Message; }

                List<Profile> add = new List<Profile>();
                if (doc != null)
                {
                    add = Subs.Build(rawKey, ki, doc);
                    if (add.Count == 0) { keyMsg = "В пуле нет доступных серверов"; PushSafe(); return; }
                }

                int fresh = 0;
                foreach (Profile np in add)
                {
                    if (core.Profiles.Exists(x => string.Equals(x.Server, np.Server, StringComparison.OrdinalIgnoreCase))) continue;
                    core.Profiles.Add(np); fresh++;
                }

                // пул не ответил — берём запасной сервер из ключа, чтобы ключ не был мёртвым
                if (add.Count == 0 && ki.Seed.Length > 0)
                {
                    Profile seed = Codec.ToProfile(rawKey);
                    if (seed != null)
                    {
                        seed.Pin = ki.Pin;
                        if (!core.Profiles.Exists(x => string.Equals(x.Server, seed.Server, StringComparison.OrdinalIgnoreCase)))
                        { core.Profiles.Add(seed); fresh++; }
                    }
                }

                if (fresh > 0) core.Selected = core.Profiles.Count - 1;
                Store.Save(core.Profiles);
                keyMsg = fresh > 0
                    ? "Добавлено серверов: " + fresh + (doc != null ? " · " + doc.Name : " · пул недоступен, один сервер")
                    : (err.Length > 0 ? "Пул недоступен: " + err : "Эти серверы уже добавлены");
            }
            catch (Exception ex) { keyMsg = "Подписка: " + Short(ex); Program.Log("sub add: " + ex); }
            PushSafe();
        }

        // Периодическое обновление подписок: при старте и раз в 6 часов.
        void StartSubRefresh()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                while (true)
                {
                    try
                    {
                        int added, dropped;
                        string err = Subs.Refresh(core.Profiles, out added, out dropped);
                        Store.Save(core.Profiles);       // метаданные (страна, порты) тоже могли измениться
                        if (core.Selected >= core.Profiles.Count) core.Selected = Math.Max(0, core.Profiles.Count - 1);
                        if (added > 0 || dropped > 0) Program.Log("subs refresh: +" + added + " -" + dropped);
                        if (err.Length > 0) Program.Log("subs refresh: " + err);
                        else Program.Log("subs refresh: +" + added + " -" + dropped + " (всего " + core.Profiles.Count + ")");
                        PushSafe();
                    }
                    catch (Exception ex) { Program.Log("subs refresh: " + ex.Message); }
                    System.Threading.Thread.Sleep(6 * 60 * 60 * 1000);
                }
            });
        }

        SshTarget srvTarget = null;
        string srvHost = "", srvUser = "", srvPin = "", srvStatus = "", srvEnteredSecret = "";
        List<string> srvKeys = new List<string>();
        bool srvBusy = false, srvInstalled = false;
        List<PoolHost> poolHosts = PoolRegistry.Load();
        string poolKeyMsg = "", poolIssuedKey = "", poolBase = "";
        NotifyIcon tray;
        bool zapBusy = false;
        bool autoZap = false;
        int zapFails = 0;
        string zapLatest = "";
        string appLatest = "", appUrl = "", appSha = "", appPatch = "";
        bool appUpdating = false;
        System.Windows.Forms.Timer zapWatch;
        string zapStatus = "", zapProgress = "";
        List<Zapret.Strategy> zapList = new List<Zapret.Strategy>();
        Dictionary<string, Zapret.Result> zapResults = new Dictionary<string, Zapret.Result>();
        int toastSeq = 0;
        bool toastOk = true;
        string toastText = "";
        bool trayHintShown = false;

        void Toast(string text, bool ok)
        {
            toastOk = ok; toastText = text; toastSeq++;
            PushSafe();
        }

        void HideToTray()
        {
            Hide();
            if (trayHintShown) return;
            trayHintShown = true;
            try
            {
                if (tray != null && tray.Visible)
                    tray.ShowBalloonTip(2500, "veil", "Свёрнуто в трей. Подключение продолжает работать.", ToolTipIcon.Info);
            }
            catch { }
        }

        void ShowFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        bool cascadeBusy = false;
        string cascadeStep = "", cascadeResult = "";
        List<string> poolNames = new List<string>();   // ключи, которые реально лежат на серверах
        bool poolNamesBusy = false;

        static int IntOr(string s, int def) { int v; return int.TryParse(s, out v) && v > 0 && v < 65536 ? v : def; }
        static string Short(Exception ex) { string m = ex.Message; return m.Length > 160 ? m.Substring(0, 160) : m; }

        // Понятный текст вместо «Permission denied (password)»
        static string SshError(Exception ex)
        {
            string m = ex.Message ?? "";
            if (ex is Renci.SshNet.Common.SshAuthenticationException || m.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0)
                return "SSH не принял логин/пароль. На Ubuntu вход root по паролю обычно выключен — укажи путь к ключу или включи PasswordAuthentication";
            if (ex is System.Net.Sockets.SocketException || m.IndexOf("connect", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Не удалось связаться с сервером по SSH: " + m + ". Проверь адрес, порт 22 и что сервер доступен";
            return "Ошибка SSH: " + Short(ex);
        }
        static string HostOf(string s) { int i = s.LastIndexOf(':'); return i > 0 ? s.Substring(0, i) : s; }
        static int PortOf(string s, int def) { int i = s.LastIndexOf(':'); int p; return i > 0 && int.TryParse(s.Substring(i + 1), out p) ? p : def; }
        static string SniOf(string s) { return HostOf(s); }

        PoolHost MakeHost(string host, string port, string user, string secret, string label, bool publisher, string role)
        {
            return new PoolHost
            {
                Label = label, Host = host, Port = int.Parse(string.IsNullOrEmpty(port) ? "22" : port),
                User = string.IsNullOrEmpty(user) ? "root" : user, Secret = secret,
                IsPublisher = publisher, Role = role
            };
        }

        void DoInstall(string domain)
        {
            try
            {
                byte[] bin = ReadResource("veil-server-linux");
                string boot = System.Text.Encoding.UTF8.GetString(ReadResource("bootstrap.sh"));
                if (bin == null || bin.Length < 1000) { srvStatus = "В сборке нет linux-бинарника"; srvBusy = false; PushSafe(); return; }

                using (SshClient sc = ServerSetup.Connect(srvTarget, 25))
                {
                    srvStatus = "Загружаю сервер…"; PushSafe();
                    string keyLine;
                    string log = ServerSetup.Install(sc, bin, boot, domain, "", out keyLine);
                    Program.Log("install log:\n" + (log.Length > 4000 ? log.Substring(log.Length - 4000) : log));

                    if (keyLine.Length == 0) { srvStatus = "Установка не вернула ключ, смотри лог"; srvBusy = false; PushSafe(); return; }

                    string[] parts = keyLine.Split('|');
                    string pay = parts[0];                       // server:port|sni|fp|psk
                    string pin = parts.Length > 1 ? parts[1] : "";
                    srvPin = pin;
                    string full = ServerSetup.Encode(pay, pin);
                    Profile p = Codec.ToProfile(full);
                    if (p != null)
                    {
                        bool dup = false;
                        foreach (Profile x in core.Profiles) if (x.Server == p.Server) dup = true;
                        if (!dup) { core.Profiles.Add(p); Store.Save(core.Profiles); }
                        core.Selected = core.Profiles.Count - 1;
                    }
                    srvKeys = ServerSetup.Keys(sc);
                    RememberSsh(srvTarget, srvEnteredSecret);
                    srvInstalled = true;
                    srvStatus = "Сервер готов · ключей: " + srvKeys.Count + (pin.Length > 0 ? " · сертификат по отпечатку" : " · Let's Encrypt");
                    keyMsg = "Ключ добавлен на главную";
                }
            }
            catch (Exception ex) { srvStatus = SshError(ex); Program.Log("install: " + ex); }
            srvBusy = false; PushSafe();
        }

        static byte[] ReadResource(string suffix)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string res = null;
            foreach (string n in asm.GetManifestResourceNames())
                if (n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { res = n; break; }
            if (res == null) return null;
            using (Stream s = asm.GetManifestResourceStream(res))
            {
                if (s == null) return null;
                var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        string BuildSnapshot()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{\"type\":\"snapshot\",\"servers\":[");
            for (int i = 0; i < core.Profiles.Count; i++)
            {
                Profile p = core.Profiles[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":\"").Append(Esc(p.Server)).Append("\"")
                  .Append(",\"cc\":\"").Append(Esc(p.Cc.Length > 0 ? p.Cc : "IP")).Append("\"")
                  .Append(",\"country\":\"").Append(Esc(p.Country.Length > 0 ? p.Country : "По IP")).Append("\"")
                  .Append(",\"city\":\"").Append(Esc(p.Sub.Length > 0
                      ? (p.City.Length > 0 ? p.City : p.Sni)
                      : (p.ExitIp.Length > 0 ? p.ExitIp : "по IP-адресу"))).Append("\"")
                  .Append(",\"ping\":").Append(p == core.Current ? core.LastPing : 0)
                  .Append(",\"load\":0,\"fav\":false,\"sub\":").Append(p.Sub.Length > 0 ? "true" : "false")
                  .Append(",\"exitIp\":\"").Append(Esc(p.ExitIp)).Append("\"")
                  .Append(",\"own\":").Append(p.Sub.Length == 0 ? "true" : "false").Append("}");
            }
            string sid = core.Current != null ? core.Current.Server : "";
            sb.Append("],\"snapshot\":{");
            sb.Append("\"state\":\"").Append(core.State).Append("\"");
            sb.Append(",\"serverId\":\"").Append(Esc(sid)).Append("\"");
            sb.Append(",\"subscription\":{\"active\":true,\"plan\":\"Личный\",\"until\":\"—\",\"usedGB\":0,\"totalGB\":0,\"devices\":1,\"deviceLimit\":5}");
            sb.Append(",\"traffic\":{\"up\":0,\"down\":0,\"uptime\":").Append(core.UptimeSec).Append("}");
            sb.Append(",\"settings\":{\"protocol\":\"veil · TLS 1.3\",\"killSwitch\":").Append(Settings.KillSwitch ? "true" : "false")
              .Append(",\"split\":").Append(Settings.Split ? "true" : "false")
              .Append(",\"autostart\":").Append(Settings.Autostart ? "true" : "false")
              .Append(",\"tun\":").Append(Settings.Tun ? "true" : "false")
              .Append(",\"dns\":\"").Append(Esc(Settings.Dns)).Append("\"")
              .Append(",\"theme\":\"").Append(Esc(Settings.Theme)).Append("\"}");
            sb.Append(",\"note\":\"").Append(Esc(core.Note)).Append("\"");
            sb.Append(",\"app\":{\"version\":\"").Append(Esc(Program.AppVersion)).Append("\"")
              .Append(",\"latest\":\"").Append(Esc(appLatest)).Append("\"")
              .Append(",\"url\":\"").Append(Esc(appUrl)).Append("\"")
              .Append(",\"updateAvailable\":").Append(appLatest.Length > 0 && Zapret.IsNewer(appLatest, Program.AppVersion) ? "true" : "false")
              .Append(",\"updating\":").Append(appUpdating ? "true" : "false")
              .Append("}");
            sb.Append(",\"zap\":{");
            string bestId = null;
            {
                int bestScore = int.MaxValue;
                foreach (var kv in zapResults)
                    if (kv.Value.Ok && (kv.Value.Youtube.Ms + kv.Value.Discord.Ms) < bestScore)
                    { bestScore = kv.Value.Youtube.Ms + kv.Value.Discord.Ms; bestId = kv.Key; }
            }
            sb.Append("\"installed\":").Append(Zapret.Installed ? "true" : "false");
            sb.Append(",\"version\":\"").Append(Esc(Zapret.Version)).Append("\"");
            sb.Append(",\"running\":").Append(Zapret.IsRunning ? "true" : "false");
            sb.Append(",\"strategy\":\"").Append(Esc(Zapret.RunningStrategy.Length > 0 ? Zapret.RunningStrategy : Zapret.SelectedStrategy)).Append("\"");
            sb.Append(",\"autoconnect\":").Append(Zapret.Autoconnect ? "true" : "false");
            sb.Append(",\"latest\":\"").Append(Esc(zapLatest)).Append("\"");
            sb.Append(",\"updateAvailable\":").Append(Zapret.IsNewer(zapLatest, Zapret.Version) ? "true" : "false");
            sb.Append(",\"blockedByTun\":").Append(Settings.Tun && (core.State == "connected" || core.State == "connecting") ? "true" : "false");
            sb.Append(",\"pausedByTun\":").Append(core.ZapPausedByTun ? "true" : "false");
            sb.Append(",\"autoStrategy\":").Append(Zapret.StateGet("autostrategy") != "0" ? "true" : "false");
            sb.Append(",\"busy\":").Append(zapBusy ? "true" : "false");
            sb.Append(",\"status\":\"").Append(Esc(zapStatus)).Append("\"");
            sb.Append(",\"best\":\"").Append(Esc(bestId ?? "")).Append("\"");
            sb.Append(",\"progress\":\"").Append(Esc(zapProgress)).Append("\"");
            sb.Append(",\"strategies\":[");
            for (int i = 0; i < zapList.Count; i++)
            {
                if (i > 0) sb.Append(',');
                Zapret.Result r;
                zapResults.TryGetValue(zapList[i].Id, out r);
                sb.Append("{\"id\":\"").Append(Esc(zapList[i].Id)).Append("\",\"name\":\"").Append(Esc(zapList[i].Name)).Append("\"");
                if (r != null)
                {
                    sb.Append(",\"ok\":").Append(r.Ok ? "true" : "false");
                    sb.Append(",\"desc\":\"").Append(Esc(r.Status)).Append("\"");
                    sb.Append(",\"yt\":\"").Append(Esc(r.Youtube.Desc)).Append("\"");
                    sb.Append(",\"dc\":\"").Append(Esc(r.Discord.Desc)).Append("\"");
                    sb.Append(",\"icmp\":\"").Append(Esc(r.IcmpText)).Append("\"");
                    sb.Append(",\"checks\":\"").Append(r.ChecksOk).Append("/").Append(r.ChecksTotal).Append("\"");
                    sb.Append(",\"ytCode\":").Append(r.Youtube.Code);
                    sb.Append(",\"ytMs\":").Append(r.Youtube.Ms);
                    sb.Append(",\"ytPass\":").Append(r.Youtube.Passed).Append(",\"ytTotal\":").Append(r.Youtube.Total);
                    sb.Append(",\"dcCode\":").Append(r.Discord.Code);
                    sb.Append(",\"dcMs\":").Append(r.Discord.Ms);
                    sb.Append(",\"dcPass\":").Append(r.Discord.Passed).Append(",\"dcTotal\":").Append(r.Discord.Total);
                    sb.Append(",\"checksOk\":").Append(r.ChecksOk).Append(",\"checksTotal\":").Append(r.ChecksTotal);
                    sb.Append(",\"best\":").Append(bestId != null && bestId == zapList[i].Id ? "true" : "false");
                    sb.Append(",\"score\":").Append(r.Ok ? (r.Youtube.Ms + r.Discord.Ms) : 99999);
                }
                sb.Append("}");
            }
            sb.Append("]}");
            sb.Append(",\"toast\":{\"seq\":").Append(toastSeq).Append(",\"ok\":").Append(toastOk ? "true" : "false")
              .Append(",\"text\":\"").Append(Esc(toastText)).Append("\"}");
            sb.Append(",\"series\":[");
            for (int i = 0; i < core.PingSeries.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(core.PingSeries[i]);
            }
            sb.Append("]");
            sb.Append(",\"seriesUnit\":\"ms\"");
            sb.Append(",\"apps\":[");
            for (int i = 0; i < apps.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"name\":\"").Append(Esc(apps[i].Name)).Append("\"")
                  .Append(",\"path\":\"").Append(Esc(apps[i].Path)).Append("\"")
                  .Append(",\"on\":").Append(apps[i].On ? "true" : "false").Append("}");
            }
            sb.Append("]");
            sb.Append(",\"keyMsg\":\"").Append(Esc(keyMsg)).Append("\"");
            sb.Append(",\"onboarded\":").Append(Settings.Onboarded ? "true" : "false");
            sb.Append(",\"srvStatus\":\"").Append(Esc(srvStatus)).Append("\"");
            sb.Append(",\"srvBusy\":").Append(srvBusy ? "true" : "false");
            sb.Append(",\"srvHost\":\"").Append(Esc(srvHost.Length > 0 ? srvHost : SshCreds.Host))
              .Append("\",\"srvUser\":\"").Append(Esc(srvUser.Length > 0 ? srvUser : (SshCreds.User.Length > 0 ? SshCreds.User : "root")))
              .Append("\",\"srvSaved\":").Append(SshCreds.Has ? "true" : "false")
              .Append(",\"srvInstalled\":").Append(srvInstalled ? "true" : "false");
            sb.Append(",\"poolServers\":[");
            for (int i = 0; i < poolHosts.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"label\":\"").Append(Esc(poolHosts[i].Label.Length > 0 ? poolHosts[i].Label : poolHosts[i].Host))
                  .Append("\",\"host\":\"").Append(Esc(poolHosts[i].Host))
                  .Append("\",\"publisher\":").Append(poolHosts[i].IsPublisher ? "true" : "false")
                  .Append(",\"role\":\"").Append(Esc(poolHosts[i].Role)).Append("\"}");
            }
            {
                string signPk = "";
                try { if (PoolIssue.HasSignKey) signPk = PoolIssue.PublicKey; } catch { }
                sb.Append("],\"signKey\":\"").Append(Esc(signPk)).Append("\"");
                sb.Append(",\"signKeyMatches\":").Append(signPk.Length > 0 && signPk == PoolClient.PublicKeyB64 ? "true" : "false");
            }
            sb.Append(",\"cascadeBusy\":").Append(cascadeBusy ? "true" : "false");
            sb.Append(",\"cascadeStep\":\"").Append(Esc(cascadeStep)).Append("\"");
            sb.Append(",\"cascadeResult\":\"").Append(Esc(cascadeResult)).Append("\"");
            sb.Append(",\"poolNames\":[");
            for (int i = 0; i < poolNames.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("\"").Append(Esc(poolNames[i])).Append("\"");
            }
            sb.Append("],\"poolNamesBusy\":").Append(poolNamesBusy ? "true" : "false");
            sb.Append(",\"poolKeyMsg\":\"").Append(Esc(poolKeyMsg))
              .Append("\",\"poolKey\":\"").Append(Esc(poolIssuedKey))
              .Append("\",\"poolHasSignKey\":").Append(PoolIssue.HasSignKey ? "true" : "false");
            sb.Append(",\"srvPoolCount\":").Append(core.Profiles.FindAll(x => x.Sub.Length > 0).Count);
            sb.Append(",\"srvOwnCount\":").Append(core.Profiles.FindAll(x => x.Sub.Length == 0).Count);
            sb.Append(",\"srvKeys\":[");
            for (int i = 0; i < srvKeys.Count; i++) { if (i > 0) sb.Append(','); sb.Append("\"").Append(Esc(srvKeys[i])).Append("\""); }
            sb.Append("]");
            sb.Append(",\"error\":\"").Append(Esc(core.State == "error" ? "Клиент не поднялся, смотри лог" : "")).Append("\"");
            sb.Append("}}");
            return sb.ToString();
        }

        static string Esc(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", " ").Replace("\r", "");
        }
    }
}

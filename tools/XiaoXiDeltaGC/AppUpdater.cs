using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace XiaoXiDeltaGC
{
    internal sealed class UpdateConfig
    {
        public string GitHubRepo;
        public string CustomManifestUrl;
        public List<string> MirrorPrefixes = new List<string>();
        public string SkippedVersion;
        public bool AutoCheckOnStartup = true;
    }

    internal sealed class UpdateReleaseInfo
    {
        public string Version;
        public string PublishedAt;
        public string Notes;
        public string ReleasePageUrl;
        public string DownloadUrl;
        public string AssetName;
        public string ExpectedSha256;
        public long ExpectedSize;
        public string SourceLabel;
        public bool IsZipAsset;
    }

    internal sealed class UpdateCheckResult
    {
        public bool Success;
        public bool NotConfigured;
        public bool HasUpdate;
        public string CurrentVersion;
        public UpdateReleaseInfo Release;
        public string ErrorMessage;
        public string CheckedVia;
    }

    internal static class AppUpdater
    {
        // 默认优先走自建服务器（国内直连 HTTPS），失败时自动回退到 GitHub Releases + 国内镜像
        // 可在 %LOCALAPPDATA%\XiaoXiDeltaGC\update_config.json 中自定义覆盖
        public const string DefaultCustomManifestUrl = "https://deltaxiaoxi.xin/xiaoxideltagc/update_manifest.json";
        public const string DefaultGitHubRepo = "DRXiaoXi/XiaoXiDeltaGC";

        public static readonly string[] DefaultMirrorPrefixes = new string[]
        {
            "https://ghfast.top/",
            "https://gh-proxy.com/",
            "https://v6.gh-proxy.com/"
        };

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };

        public static string CurrentVersion
        {
            get
            {
                try
                {
                    var v = Assembly.GetExecutingAssembly().GetName().Version;
                    if (v != null)
                    {
                        if (v.Build > 0) return string.Format("{0}.{1}.{2}", v.Major, v.Minor, v.Build);
                        return string.Format("{0}.{1}.0", v.Major, v.Minor);
                    }
                }
                catch { }
                return "3.2.0";
            }
        }

        public static string ConfigFilePath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XiaoXiDeltaGC");
                return Path.Combine(dir, "update_config.json");
            }
        }

        public static UpdateConfig LoadConfig()
        {
            var cfg = new UpdateConfig
            {
                GitHubRepo = DefaultGitHubRepo,
                CustomManifestUrl = DefaultCustomManifestUrl,
                MirrorPrefixes = new List<string>(DefaultMirrorPrefixes),
                SkippedVersion = "",
                AutoCheckOnStartup = true
            };
            try
            {
                string path = ConfigFilePath;
                if (File.Exists(path))
                {
                    string raw = File.ReadAllText(path, Encoding.UTF8);
                    var dict = Json.DeserializeObject(raw) as Dictionary<string, object>;
                    if (dict != null)
                    {
                        string repo = GetStr(dict, "gitHubRepo");
                        if (!string.IsNullOrWhiteSpace(repo)) cfg.GitHubRepo = NormalizeRepoSlug(repo);
                        string customUrl = GetStr(dict, "customManifestUrl");
                        if (!string.IsNullOrWhiteSpace(customUrl)) cfg.CustomManifestUrl = customUrl.Trim();
                        string skipped = GetStr(dict, "skippedVersion");
                        if (!string.IsNullOrWhiteSpace(skipped)) cfg.SkippedVersion = skipped.Trim();
                        object ac;
                        if (dict.TryGetValue("autoCheckOnStartup", out ac) && ac is bool)
                            cfg.AutoCheckOnStartup = (bool)ac;

                        object mObj;
                        if (dict.TryGetValue("mirrorPrefixes", out mObj) && mObj is object[])
                        {
                            var arr = (object[])mObj;
                            var list = new List<string>();
                            for (int i = 0; i < arr.Length; i++)
                            {
                                string s = Convert.ToString(arr[i]);
                                if (!string.IsNullOrWhiteSpace(s))
                                {
                                    s = s.Trim();
                                    if (!s.EndsWith("/", StringComparison.Ordinal)) s += "/";
                                    list.Add(s);
                                }
                            }
                            if (list.Count > 0) cfg.MirrorPrefixes = list;
                        }
                    }
                }
            }
            catch { }
            return cfg;
        }

        public static void SaveConfig(UpdateConfig cfg)
        {
            if (cfg == null) return;
            try
            {
                string path = ConfigFilePath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var obj = new Dictionary<string, object>
                {
                    { "gitHubRepo", NormalizeRepoSlug(cfg.GitHubRepo) },
                    { "customManifestUrl", (cfg.CustomManifestUrl ?? "").Trim() },
                    { "mirrorPrefixes", cfg.MirrorPrefixes != null && cfg.MirrorPrefixes.Count > 0 ? cfg.MirrorPrefixes.ToArray() : DefaultMirrorPrefixes },
                    { "skippedVersion", (cfg.SkippedVersion ?? "").Trim() },
                    { "autoCheckOnStartup", cfg.AutoCheckOnStartup }
                };
                File.WriteAllText(path, Json.Serialize(obj), new UTF8Encoding(false));
            }
            catch { }
        }

        public static string NormalizeRepoSlug(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return "";
            string s = input.Trim();
            int idx = s.IndexOf("github.com/", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) s = s.Substring(idx + "github.com/".Length);
            s = s.Trim('/');
            string[] parts = s.Split('/');
            if (parts.Length >= 2)
            {
                string repo = parts[1];
                if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                    repo = repo.Substring(0, repo.Length - 4);
                return parts[0] + "/" + repo;
            }
            return s;
        }

        public static bool IsConfigured(UpdateConfig cfg)
        {
            if (cfg == null) return false;
            if (!string.IsNullOrWhiteSpace(cfg.CustomManifestUrl)) return true;
            return !string.IsNullOrWhiteSpace(cfg.GitHubRepo) && cfg.GitHubRepo.IndexOf('/') > 0;
        }

        public static int CompareVersions(string v1, string v2)
        {
            var a = ParseVersionParts(v1);
            var b = ParseVersionParts(v2);
            int max = Math.Max(a.Length, b.Length);
            for (int i = 0; i < max; i++)
            {
                int va = i < a.Length ? a[i] : 0;
                int vb = i < b.Length ? b[i] : 0;
                if (va != vb) return va.CompareTo(vb);
            }
            return 0;
        }

        private static int[] ParseVersionParts(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new int[] { 0 };
            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int dash = s.IndexOfAny(new char[] { '-', '+', ' ' });
            if (dash > 0) s = s.Substring(0, dash);
            string[] parts = s.Split('.');
            var res = new List<int>();
            for (int i = 0; i < parts.Length; i++)
            {
                int n;
                if (int.TryParse(parts[i], out n)) res.Add(n);
                else res.Add(0);
            }
            return res.Count > 0 ? res.ToArray() : new int[] { 0 };
        }

        private static void EnsureTls12()
        {
            try
            {
                // SecurityProtocolType.Tls12 = 3072 (safe on .NET 4.5+)
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            }
            catch { }
        }

        public static UpdateCheckResult CheckForUpdate(UpdateConfig cfgOverride, CancellationToken ct)
        {
            EnsureTls12();
            var cfg = cfgOverride ?? LoadConfig();
            string curVer = CurrentVersion;

            if (!IsConfigured(cfg))
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    NotConfigured = true,
                    CurrentVersion = curVer,
                    ErrorMessage = "尚未配置更新源（请先填写 GitHub 仓库名如 Owner/Repo，或自定义 update_manifest.json 地址）。"
                };
            }

            var errors = new List<string>();
            var candidates = BuildManifestCandidates(cfg);

            for (int i = 0; i < candidates.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var cand = candidates[i];
                try
                {
                    string body = HttpGetString(cand.Item1, 9000, ct);
                    if (string.IsNullOrWhiteSpace(body)) continue;

                    UpdateReleaseInfo rel = cand.Item3
                        ? ParseGitHubApiRelease(body, cfg, cand.Item2)
                        : ParseManifestJson(body, cand.Item1, cfg, cand.Item2);

                    if (rel != null && !string.IsNullOrWhiteSpace(rel.Version) && !string.IsNullOrWhiteSpace(rel.DownloadUrl))
                    {
                        bool hasNew = CompareVersions(rel.Version, curVer) > 0;
                        return new UpdateCheckResult
                        {
                            Success = true,
                            HasUpdate = hasNew,
                            CurrentVersion = curVer,
                            Release = rel,
                            CheckedVia = cand.Item2
                        };
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(cand.Item2 + ": " + ex.Message);
                }
            }

            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = curVer,
                ErrorMessage = errors.Count > 0 ? string.Join(" | ", errors.Take(3)) : "无法连接更新服务器"
            };
        }

        // Item1 = URL, Item2 = SourceLabel, Item3 = IsGitHubApiJson
        private static List<Tuple<string, string, bool>> BuildManifestCandidates(UpdateConfig cfg)
        {
            var list = new List<Tuple<string, string, bool>>();

            if (!string.IsNullOrWhiteSpace(cfg.CustomManifestUrl))
            {
                string customUrl = cfg.CustomManifestUrl.Trim();
                string label = customUrl.IndexOf("deltaxiaoxi.xin", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "自建服务器 (deltaxiaoxi.xin)"
                    : "自定义更新源";
                list.Add(Tuple.Create(customUrl, label, false));
            }

            if (!string.IsNullOrWhiteSpace(cfg.GitHubRepo) && cfg.GitHubRepo.IndexOf('/') > 0)
            {
                string repo = NormalizeRepoSlug(cfg.GitHubRepo);
                string rawManifestUrl = string.Format("https://github.com/{0}/releases/latest/download/update_manifest.json", repo);

                // 1. Direct GitHub Releases asset download (no 60/hr API rate limit!)
                list.Add(Tuple.Create(rawManifestUrl, "GitHub 直连", false));

                // 2. Domestic mirror fallbacks for manifest
                var mirrors = (cfg.MirrorPrefixes != null && cfg.MirrorPrefixes.Count > 0) ? cfg.MirrorPrefixes : new List<string>(DefaultMirrorPrefixes);
                for (int i = 0; i < mirrors.Count; i++)
                {
                    string m = mirrors[i];
                    if (string.IsNullOrWhiteSpace(m)) continue;
                    string prefix = m.EndsWith("/", StringComparison.Ordinal) ? m : (m + "/");
                    string hostTag = ExtractHostLabel(prefix);
                    list.Add(Tuple.Create(prefix + rawManifestUrl, "国内镜像 (" + hostTag + ")", false));
                }

                // 3. Fallback: GitHub Releases API (works even if release didn't upload update_manifest.json)
                string apiUrl = string.Format("https://api.github.com/repos/{0}/releases/latest", repo);
                list.Add(Tuple.Create(apiUrl, "GitHub API", true));
            }

            return list;
        }

        private static UpdateReleaseInfo ParseManifestJson(string jsonText, string manifestUrl, UpdateConfig cfg, string sourceLabel)
        {
            var dict = Json.DeserializeObject(jsonText) as Dictionary<string, object>;
            if (dict == null) return null;

            string ver = GetStr(dict, "version");
            if (string.IsNullOrWhiteSpace(ver)) return null;

            string exeUrl = GetStr(dict, "exeUrl");
            string exeFile = GetStr(dict, "exeFile");
            string exeSha = GetStr(dict, "exeSha256");
            long exeSize = GetLong(dict, "exeSize");

            string zipUrl = GetStr(dict, "zipUrl");
            string zipFile = GetStr(dict, "zipFile");
            string zipSha = GetStr(dict, "zipSha256");
            long zipSize = GetLong(dict, "zipSize");

            string downloadUrl = "";
            string assetName = "";
            string sha = "";
            long size = 0;
            bool isZip = false;

            if (!string.IsNullOrWhiteSpace(exeUrl) || !string.IsNullOrWhiteSpace(exeFile))
            {
                assetName = !string.IsNullOrWhiteSpace(exeFile) ? exeFile : "XiaoXiDeltaGC.exe";
                downloadUrl = !string.IsNullOrWhiteSpace(exeUrl) ? exeUrl : ResolveRelativeAssetUrl(manifestUrl, assetName);
                sha = exeSha;
                size = exeSize;
                isZip = false;
            }
            else if (!string.IsNullOrWhiteSpace(zipUrl) || !string.IsNullOrWhiteSpace(zipFile))
            {
                assetName = !string.IsNullOrWhiteSpace(zipFile) ? zipFile : "XiaoXiDeltaGC_Portable.zip";
                downloadUrl = !string.IsNullOrWhiteSpace(zipUrl) ? zipUrl : ResolveRelativeAssetUrl(manifestUrl, assetName);
                sha = zipSha;
                size = zipSize;
                isZip = true;
            }

            string pageUrl = GetStr(dict, "releaseUrl");
            if (string.IsNullOrWhiteSpace(pageUrl) && !string.IsNullOrWhiteSpace(cfg.GitHubRepo))
                pageUrl = string.Format("https://github.com/{0}/releases/latest", NormalizeRepoSlug(cfg.GitHubRepo));

            return new UpdateReleaseInfo
            {
                Version = ver.Trim(),
                PublishedAt = GetStr(dict, "publishedAt"),
                Notes = GetStr(dict, "notes"),
                ReleasePageUrl = pageUrl,
                DownloadUrl = downloadUrl,
                AssetName = assetName,
                ExpectedSha256 = (sha ?? "").Trim().ToLowerInvariant(),
                ExpectedSize = size,
                SourceLabel = sourceLabel,
                IsZipAsset = isZip
            };
        }

        private static UpdateReleaseInfo ParseGitHubApiRelease(string jsonText, UpdateConfig cfg, string sourceLabel)
        {
            var dict = Json.DeserializeObject(jsonText) as Dictionary<string, object>;
            if (dict == null) return null;

            string tag = GetStr(dict, "tag_name");
            if (string.IsNullOrWhiteSpace(tag)) tag = GetStr(dict, "name");
            if (string.IsNullOrWhiteSpace(tag)) return null;

            string pageUrl = GetStr(dict, "html_url");
            string notes = GetStr(dict, "body");
            string pub = GetStr(dict, "published_at");

            object assetsObj;
            if (!dict.TryGetValue("assets", out assetsObj) || !(assetsObj is object[])) return null;
            var assets = (object[])assetsObj;

            string exeUrl = null, exeName = null; long exeSize = 0;
            string zipUrl = null, zipName = null; long zipSize = 0;
            string shaUrl = null;

            for (int i = 0; i < assets.Length; i++)
            {
                var a = assets[i] as Dictionary<string, object>;
                if (a == null) continue;
                string name = GetStr(a, "name");
                string url = GetStr(a, "browser_download_url");
                long sz = GetLong(a, "size");
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;

                if (name.Equals("XiaoXiDeltaGC.exe", StringComparison.OrdinalIgnoreCase))
                {
                    exeName = name; exeUrl = url; exeSize = sz;
                }
                else if (name.IndexOf("Portable", StringComparison.OrdinalIgnoreCase) >= 0 && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    zipName = name; zipUrl = url; zipSize = sz;
                }
                else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    shaUrl = url;
                }
            }

            string targetUrl = !string.IsNullOrEmpty(exeUrl) ? exeUrl : zipUrl;
            string targetName = !string.IsNullOrEmpty(exeUrl) ? exeName : zipName;
            long targetSize = !string.IsNullOrEmpty(exeUrl) ? exeSize : zipSize;
            bool isZip = string.IsNullOrEmpty(exeUrl);
            if (string.IsNullOrEmpty(targetUrl)) return null;

            string expectedSha = "";
            if (!string.IsNullOrEmpty(shaUrl))
            {
                try
                {
                    string shaBody = HttpGetString(shaUrl, 6000, CancellationToken.None);
                    expectedSha = ExtractSha256ForFile(shaBody, targetName);
                }
                catch { }
            }

            return new UpdateReleaseInfo
            {
                Version = tag.Trim().TrimStart('v', 'V'),
                PublishedAt = pub,
                Notes = notes,
                ReleasePageUrl = pageUrl,
                DownloadUrl = targetUrl,
                AssetName = targetName,
                ExpectedSha256 = expectedSha,
                ExpectedSize = targetSize,
                SourceLabel = sourceLabel,
                IsZipAsset = isZip
            };
        }

        public static string ExtractSha256ForFile(string sha256SumsText, string fileName)
        {
            if (string.IsNullOrWhiteSpace(sha256SumsText) || string.IsNullOrWhiteSpace(fileName)) return "";
            string[] lines = sha256SumsText.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.IndexOf(fileName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string[] toks = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (toks.Length >= 2 && toks[0].Length == 64)
                        return toks[0].ToLowerInvariant();
                }
            }
            return "";
        }

        private static string ResolveRelativeAssetUrl(string manifestUrl, string fileName)
        {
            int slash = manifestUrl.LastIndexOf('/');
            if (slash > 8) return manifestUrl.Substring(0, slash + 1) + fileName;
            return fileName;
        }

        private static string ExtractHostLabel(string url)
        {
            try
            {
                var u = new Uri(url);
                return u.Host;
            }
            catch { return url; }
        }

        private static string HttpGetString(string url, int timeoutMs, CancellationToken ct)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "XiaoXiDeltaGC/" + CurrentVersion;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

            using (ct.Register(() => { try { req.Abort(); } catch { } }))
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var stream = resp.GetResponseStream())
            using (var sr = new StreamReader(stream, Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        public static List<Tuple<string, string>> BuildDownloadCandidates(UpdateReleaseInfo rel, UpdateConfig cfg)
        {
            var urls = new List<Tuple<string, string>>();
            if (rel == null || string.IsNullOrWhiteSpace(rel.DownloadUrl)) return urls;

            string primary = rel.DownloadUrl.Trim();
            urls.Add(Tuple.Create(primary, string.IsNullOrEmpty(rel.SourceLabel) ? "主线路" : rel.SourceLabel));

            // If primary is a raw github.com URL, add mirror fallbacks; if primary already went through a mirror, also add direct GitHub + other mirrors
            string bareGithub = primary;
            int ghIdx = primary.IndexOf("https://github.com/", StringComparison.OrdinalIgnoreCase);
            if (ghIdx > 0)
            {
                bareGithub = primary.Substring(ghIdx);
                urls.Add(Tuple.Create(bareGithub, "GitHub 直连"));
            }

            // Dual-channel fallback: if primary is a self-hosted/custom URL and GitHubRepo is configured,
            // also append GitHub release asset URL + domestic mirrors so binary download stays resilient.
            if (!bareGithub.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
                && cfg != null
                && !string.IsNullOrWhiteSpace(cfg.GitHubRepo)
                && cfg.GitHubRepo.IndexOf('/') > 0
                && !string.IsNullOrWhiteSpace(rel.Version)
                && !string.IsNullOrWhiteSpace(rel.AssetName))
            {
                string repo = NormalizeRepoSlug(cfg.GitHubRepo);
                string tag = rel.Version.Trim().TrimStart('v', 'V');
                string ghFallback = string.Format("https://github.com/{0}/releases/download/v{1}/{2}", repo, tag, rel.AssetName);
                if (!urls.Any(u => u.Item1.Equals(ghFallback, StringComparison.OrdinalIgnoreCase)))
                {
                    urls.Add(Tuple.Create(ghFallback, "GitHub 备用源"));
                }
                bareGithub = ghFallback;
            }

            if (bareGithub.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                var mirrors = (cfg != null && cfg.MirrorPrefixes != null && cfg.MirrorPrefixes.Count > 0)
                    ? cfg.MirrorPrefixes : new List<string>(DefaultMirrorPrefixes);
                for (int i = 0; i < mirrors.Count; i++)
                {
                    string m = mirrors[i];
                    if (string.IsNullOrWhiteSpace(m)) continue;
                    string prefix = m.EndsWith("/", StringComparison.Ordinal) ? m : (m + "/");
                    string cand = prefix + bareGithub;
                    if (!urls.Any(u => u.Item1.Equals(cand, StringComparison.OrdinalIgnoreCase)))
                    {
                        urls.Add(Tuple.Create(cand, "国内镜像 (" + ExtractHostLabel(prefix) + ")"));
                    }
                }
            }
            return urls;
        }

        public static string DownloadAndVerifyToTempExe(
            UpdateReleaseInfo rel,
            UpdateConfig cfg,
            Action<long, long, string> onProgress,
            CancellationToken ct)
        {
            EnsureTls12();
            if (rel == null || string.IsNullOrWhiteSpace(rel.DownloadUrl))
                throw new InvalidOperationException("更新包下载地址为空");

            string tempDir = Path.Combine(Path.GetTempPath(), "XiaoXiDeltaGC_Update_" + DateTime.Now.ToString("yyyyMMddHHmmss"));
            Directory.CreateDirectory(tempDir);

            string rawDownloadPath = Path.Combine(tempDir, string.IsNullOrWhiteSpace(rel.AssetName) ? "update_payload.bin" : Path.GetFileName(rel.AssetName));
            var candidates = BuildDownloadCandidates(rel, cfg);
            Exception lastErr = null;
            bool downloaded = false;

            for (int i = 0; i < candidates.Count; i++)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException();
                string url = candidates[i].Item1;
                string label = candidates[i].Item2;
                try
                {
                    if (onProgress != null) onProgress(0, rel.ExpectedSize, "正在连接 " + label + " ...");
                    HttpDownloadFile(url, rawDownloadPath, rel.ExpectedSize, label, onProgress, ct);
                    downloaded = true;
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    lastErr = ex;
                    try { if (File.Exists(rawDownloadPath)) File.Delete(rawDownloadPath); } catch { }
                }
            }

            if (!downloaded)
                throw new IOException("所有下载线路均失败：" + (lastErr != null ? lastErr.Message : "未知网络错误"));

            // Mandatory SHA-256 verification when ExpectedSha256 is provided
            if (!string.IsNullOrWhiteSpace(rel.ExpectedSha256))
            {
                if (onProgress != null) onProgress(1, 1, "正在校验 SHA-256 安全指纹...");
                string actualSha = ComputeFileSha256(rawDownloadPath);
                if (!actualSha.Equals(rel.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(rawDownloadPath); } catch { }
                    throw new InvalidDataException(string.Format("SHA-256 校验不通过，已中止替换！\r\n期望: {0}\r\n实际: {1}", rel.ExpectedSha256, actualSha));
                }
            }
            else
            {
                throw new InvalidDataException("更新清单未提供 SHA-256 指纹，出于安全策略拒绝自动替换本地可执行文件。");
            }

            string finalExePath = Path.Combine(tempDir, "XiaoXiDeltaGC_new.exe");
            if (rel.IsZipAsset || rawDownloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                if (onProgress != null) onProgress(1, 1, "正在从压缩包提取主程序...");
                bool found = false;
                using (var archive = ZipFile.OpenRead(rawDownloadPath))
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.Name.Equals("XiaoXiDeltaGC.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            entry.ExtractToFile(finalExePath, true);
                            found = true;
                            break;
                        }
                    }
                }
                if (!found) throw new InvalidDataException("下载的更新压缩包中未找到 XiaoXiDeltaGC.exe");
            }
            else
            {
                File.Copy(rawDownloadPath, finalExePath, true);
            }

            // Basic PE header sanity check ("MZ")
            byte[] mz = new byte[2];
            using (var fs = File.OpenRead(finalExePath))
            {
                if (fs.Length < 65536 || fs.Read(mz, 0, 2) < 2 || mz[0] != (byte)'M' || mz[1] != (byte)'Z')
                    throw new InvalidDataException("下载的文件不是有效的 Windows 可执行程序（PE 头校验失败）。");
            }

            return finalExePath;
        }

        private static void HttpDownloadFile(string url, string destPath, long expectedSize, string label, Action<long, long, string> onProgress, CancellationToken ct)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 20000;
            req.UserAgent = "XiaoXiDeltaGC/" + CurrentVersion;

            using (ct.Register(() => { try { req.Abort(); } catch { } }))
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var net = resp.GetResponseStream())
            using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                long total = resp.ContentLength > 0 ? resp.ContentLength : expectedSize;
                byte[] buf = new byte[32768];
                long done = 0;
                var sw = Stopwatch.StartNew();
                long lastReportMs = 0;
                int n;
                while ((n = net.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ct.IsCancellationRequested) throw new OperationCanceledException();
                    fs.Write(buf, 0, n);
                    done += n;
                    if (onProgress != null && (sw.ElapsedMilliseconds - lastReportMs >= 80 || (total > 0 && done >= total)))
                    {
                        lastReportMs = sw.ElapsedMilliseconds;
                        double kbPerSec = sw.Elapsed.TotalSeconds > 0.1 ? (done / 1024.0 / sw.Elapsed.TotalSeconds) : 0;
                        string status = total > 0
                            ? string.Format("正在从 {0} 下载: {1:F2} / {2:F2} MB ({3:F0} KB/s)", label, done / 1048576.0, total / 1048576.0, kbPerSec)
                            : string.Format("正在从 {0} 下载: {1:F2} MB ({2:F0} KB/s)", label, done / 1048576.0, kbPerSec);
                        onProgress(done, total, status);
                    }
                }
            }
        }

        public static string ComputeFileSha256(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(filePath))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static bool CanWriteToDirectory(string dirPath)
        {
            try
            {
                string probe = Path.Combine(dirPath, ".upd_write_probe_" + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static string CreateReplaceHelperScript(string newExePath, string targetExePath, int waitPid, bool relaunch)
        {
            string scriptDir = Path.GetDirectoryName(newExePath);
            string ps1Path = Path.Combine(scriptDir, "apply_update.ps1");

            var sb = new StringBuilder();
            sb.AppendLine("param(");
            sb.AppendLine("    [int]$WaitPid,");
            sb.AppendLine("    [string]$NewExe,");
            sb.AppendLine("    [string]$TargetExe,");
            sb.AppendLine("    [int]$Relaunch");
            sb.AppendLine(")");
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine("for ($i = 0; $i -lt 60; $i++) {");
            sb.AppendLine("    if (-not (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue)) { break }");
            sb.AppendLine("    Start-Sleep -Milliseconds 250");
            sb.AppendLine("}");
            sb.AppendLine("Start-Sleep -Milliseconds 300");
            sb.AppendLine("$bak = $TargetExe + '.bak'");
            sb.AppendLine("try {");
            sb.AppendLine("    if (Test-Path $bak) { Remove-Item $bak -Force -ErrorAction SilentlyContinue }");
            sb.AppendLine("    if (Test-Path $TargetExe) { Move-Item -Path $TargetExe -Destination $bak -Force }");
            sb.AppendLine("    Copy-Item -Path $NewExe -Destination $TargetExe -Force");
            sb.AppendLine("    if (Test-Path $bak) { Remove-Item $bak -Force -ErrorAction SilentlyContinue }");
            sb.AppendLine("} catch {");
            sb.AppendLine("    if ((Test-Path $bak) -and (-not (Test-Path $TargetExe))) {");
            sb.AppendLine("        Move-Item -Path $bak -Destination $TargetExe -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("    }");
            sb.AppendLine("    throw");
            sb.AppendLine("}");
            sb.AppendLine("if ($Relaunch -eq 1) {");
            sb.AppendLine("    Start-Process -FilePath $TargetExe -WorkingDirectory (Split-Path -Parent $TargetExe)");
            sb.AppendLine("}");
            sb.AppendLine("Start-Sleep -Milliseconds 500");
            sb.AppendLine("Remove-Item -Path (Split-Path -Parent $NewExe) -Recurse -Force -ErrorAction SilentlyContinue");

            File.WriteAllText(ps1Path, sb.ToString(), new UTF8Encoding(false));
            return ps1Path;
        }

        public static void LaunchSelfReplaceAndExit(string newExePath, Action beforeExitCleanup)
        {
            string targetExe = Application.ExecutablePath;
            string targetDir = Path.GetDirectoryName(targetExe);
            int pid = Process.GetCurrentProcess().Id;
            string ps1Path = CreateReplaceHelperScript(newExePath, targetExe, pid, true);

            bool needUac = !CanWriteToDirectory(targetDir);
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = string.Format("-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{0}\" -WaitPid {1} -NewExe \"{2}\" -TargetExe \"{3}\" -Relaunch 1",
                    ps1Path, pid, newExePath, targetExe),
                UseShellExecute = needUac,
                CreateNoWindow = !needUac,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            if (needUac) psi.Verb = "runas";

            if (beforeExitCleanup != null)
            {
                try { beforeExitCleanup(); } catch { }
            }

            Process.Start(psi);
            Application.Exit();
        }

        private static string GetStr(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToString(v);
            return "";
        }

        private static long GetLong(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                long n;
                if (long.TryParse(Convert.ToString(v), out n)) return n;
            }
            return 0;
        }
    }

    internal sealed class UpdateDialog : Form
    {
        private readonly float _dpi;
        private readonly Action _beforeExitCleanup;
        private UpdateConfig _cfg;
        private UpdateCheckResult _result;
        private CancellationTokenSource _cts;
        private bool _isWorking;

        private Label _lblTitle;
        private StatusPillLabel _pillVer;
        private Label _lblMeta;
        private TextBox _txtNotes;
        private Label _lblRepo;
        private TextBox _txtRepo;
        private Label _lblProgress;
        private ProgressBar _bar;
        private FlatButton _btnUpdate;
        private FlatButton _btnRecheck;
        private FlatButton _btnSkip;
        private FlatButton _btnOpenPage;
        private FlatButton _btnClose;

        private int S(int px) { return (int)Math.Round(px * _dpi); }

        public UpdateDialog(UpdateCheckResult initialResult, float dpiScale, Icon icon, Action beforeExitCleanup)
        {
            _dpi = dpiScale;
            _result = initialResult;
            _cfg = AppUpdater.LoadConfig();
            _beforeExitCleanup = beforeExitCleanup;

            AutoScaleMode = AutoScaleMode.None;
            Text = "软件自动更新 — 晓夕洲GC检测工具";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(S(560), S(430));
            BackColor = Theme.BgDark;
            ForeColor = Theme.TextPrimary;
            Font = new Font("Microsoft YaHei UI", 9.0f);
            if (icon != null) Icon = icon;

            BuildUi();
            RenderState();

            FormClosing += (s, e) =>
            {
                if (_cts != null) _cts.Cancel();
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UxThemeHelper.ApplyDarkTitleBar(this);
        }

        private void BuildUi()
        {
            int pad = S(16);
            int w = ClientSize.Width - pad * 2;
            int y = S(14);

            _lblTitle = new Label
            {
                Text = "检查软件更新",
                ForeColor = Theme.TextPrimary,
                Font = new Font("Microsoft YaHei UI", 11.2f, FontStyle.Bold),
                Bounds = new Rectangle(pad, y, w - S(130), S(26))
            };
            _pillVer = new StatusPillLabel();
            _pillVer.SetStatus("v" + AppUpdater.CurrentVersion, Theme.AccentCyan);
            _pillVer.Location = new Point(pad + w - _pillVer.Width, y + S(3));

            y += S(30);
            _lblMeta = new Label
            {
                Text = "",
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 8.5f),
                Bounds = new Rectangle(pad, y, w, S(22))
            };

            y += S(26);
            _txtNotes = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Theme.CardBg,
                ForeColor = Theme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Microsoft YaHei UI", 8.8f),
                Bounds = new Rectangle(pad, y, w, S(186))
            };

            y += S(196);
            _lblRepo = new Label
            {
                Text = "主更新源（默认自建服务器 deltaxiaoxi.xin，GitHub 自动兜底）：",
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 8.2f),
                Bounds = new Rectangle(pad, y, w, S(18))
            };

            y += S(20);
            _txtRepo = new TextBox
            {
                BackColor = Theme.CardBgAlt,
                ForeColor = Theme.TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 8.8f),
                Text = !string.IsNullOrWhiteSpace(_cfg.CustomManifestUrl) ? _cfg.CustomManifestUrl : _cfg.GitHubRepo,
                Bounds = new Rectangle(pad, y, w - S(96), S(24))
            };
            _btnRecheck = new FlatButton
            {
                Text = "保存并检查",
                Font = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Bold),
                Bounds = new Rectangle(pad + w - S(90), y - S(1), S(90), S(26))
            };
            _btnRecheck.Click += (s, e) => OnSaveAndRecheck();

            y += S(34);
            _lblProgress = new Label
            {
                Text = "下载完成后将自动校验 SHA-256 指纹、原地替换主程序并重启。",
                ForeColor = Theme.TextSecondary,
                Font = new Font("Microsoft YaHei UI", 8.2f),
                Bounds = new Rectangle(pad, y, w, S(18)),
                AutoEllipsis = true
            };

            y += S(22);
            _bar = new ProgressBar
            {
                Style = ProgressBarStyle.Continuous,
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Bounds = new Rectangle(pad, y, w, S(16))
            };

            y += S(28);
            int btnH = S(32);
            _btnUpdate = new FlatButton
            {
                Text = "立即更新并重启",
                NormalColor = Theme.AccentGreen,
                HoverColor = Theme.AccentGreenHover,
                BorderColor = Color.Transparent,
                HoverBorderColor = Color.Transparent,
                ForeColor = Color.FromArgb(10, 18, 14),
                Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold),
                Bounds = new Rectangle(pad, y, S(132), btnH)
            };
            _btnUpdate.Click += (s, e) => OnStartDownloadAndApply();

            _btnOpenPage = new FlatButton
            {
                Text = "打开 Release 页",
                Font = new Font("Microsoft YaHei UI", 8.4f),
                Bounds = new Rectangle(pad + S(140), y, S(116), btnH)
            };
            _btnOpenPage.Click += (s, e) =>
            {
                string url = (_result != null && _result.Release != null && !string.IsNullOrWhiteSpace(_result.Release.ReleasePageUrl))
                    ? _result.Release.ReleasePageUrl
                    : (!string.IsNullOrWhiteSpace(_cfg.GitHubRepo) ? ("https://github.com/" + AppUpdater.NormalizeRepoSlug(_cfg.GitHubRepo) + "/releases") : "");
                if (!string.IsNullOrWhiteSpace(url))
                {
                    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                }
            };

            _btnSkip = new FlatButton
            {
                Text = "跳过此版本",
                Font = new Font("Microsoft YaHei UI", 8.4f),
                Bounds = new Rectangle(pad + S(264), y, S(94), btnH)
            };
            _btnSkip.Click += (s, e) =>
            {
                if (_result != null && _result.Release != null && !string.IsNullOrWhiteSpace(_result.Release.Version))
                {
                    _cfg.SkippedVersion = _result.Release.Version;
                    AppUpdater.SaveConfig(_cfg);
                }
                Close();
            };

            _btnClose = new FlatButton
            {
                Text = "关闭",
                Font = new Font("Microsoft YaHei UI", 8.4f),
                Bounds = new Rectangle(pad + w - S(76), y, S(76), btnH)
            };
            _btnClose.Click += (s, e) => Close();

            Controls.AddRange(new Control[]
            {
                _lblTitle, _pillVer, _lblMeta, _txtNotes,
                _lblRepo, _txtRepo, _btnRecheck,
                _lblProgress, _bar,
                _btnUpdate, _btnOpenPage, _btnSkip, _btnClose
            });
        }

        private void RenderState()
        {
            int pad = S(16);
            int w = ClientSize.Width - pad * 2;
            if (_result == null)
            {
                _lblTitle.Text = "正在检查更新...";
                _pillVer.SetStatus("检测中", Theme.AccentCyan);
                _pillVer.Location = new Point(pad + w - _pillVer.Width, S(17));
                _lblMeta.Text = "当前版本: v" + AppUpdater.CurrentVersion;
                _txtNotes.Text = "正在连接自建更新服务器 (deltaxiaoxi.xin) 与 GitHub 备用源...";
                _btnUpdate.Enabled = false;
                _btnSkip.Enabled = false;
                return;
            }

            if (_result.NotConfigured)
            {
                _lblTitle.Text = "请先配置更新仓库地址";
                _pillVer.SetStatus("未配置", Theme.WarnAmber);
                _pillVer.Location = new Point(pad + w - _pillVer.Width, S(17));
                _lblMeta.Text = "当前版本: v" + _result.CurrentVersion;
                _txtNotes.Text = "请在下方输入框填写你的 GitHub 仓库（例如：XiaoXi/XiaoXiDeltaGC）或自定义 update_manifest.json 链接，然后点击「保存并检查」。\r\n\r\n发布新版本流程：\r\n1. 运行 package.ps1 生成 release\\ 目录（已自动包含 XiaoXiDeltaGC.exe、update_manifest.json 与 SHA256SUMS.txt）\r\n2. 在 GitHub Releases 创建新 Release 并上传 release\\ 目录内的全部文件\r\n3. 客户端启动将自动静默检查更新，国内网络会自动切换镜像源并校验 SHA-256 后一键热替换重启。";
                _btnUpdate.Enabled = false;
                _btnSkip.Enabled = false;
                _btnOpenPage.Enabled = false;
                return;
            }

            if (!_result.Success)
            {
                _lblTitle.Text = "检查更新失败";
                _pillVer.SetStatus("网络异常", Theme.DangerRed);
                _pillVer.Location = new Point(pad + w - _pillVer.Width, S(17));
                _lblMeta.Text = "当前版本: v" + _result.CurrentVersion + " | 已尝试自建服务器与 GitHub/镜像兜底";
                _txtNotes.Text = "错误详情：\r\n" + (_result.ErrorMessage ?? "未知错误") + "\r\n\r\n可检查网络连接、代理设置或确认上方仓库地址是否正确。";
                _btnUpdate.Enabled = false;
                _btnSkip.Enabled = false;
                _btnOpenPage.Enabled = !string.IsNullOrWhiteSpace(_cfg.GitHubRepo);
                return;
            }

            var rel = _result.Release;
            if (_result.HasUpdate && rel != null)
            {
                _lblTitle.Text = string.Format("发现新版本 v{0}", rel.Version);
                _pillVer.SetStatus("可更新", Theme.AccentGreen);
                _pillVer.Location = new Point(pad + w - _pillVer.Width, S(17));
                string sizeStr = rel.ExpectedSize > 0 ? string.Format(" | 约 {0:F2} MB", rel.ExpectedSize / 1048576.0) : "";
                _lblMeta.Text = string.Format("当前 v{0} → 最新 v{1}{2} | 来源: {3}", _result.CurrentVersion, rel.Version, sizeStr, _result.CheckedVia ?? "GitHub");
                string notes = string.IsNullOrWhiteSpace(rel.Notes) ? "包含性能优化、问题修复与最新检测规则升级。" : rel.Notes.Replace("\r\n", "\n").Replace("\n", "\r\n");
                string shaLine = !string.IsNullOrWhiteSpace(rel.ExpectedSha256) ? ("\r\n\r\nSHA-256: " + rel.ExpectedSha256) : "";
                _txtNotes.Text = notes + shaLine;
                _btnUpdate.Enabled = true;
                _btnSkip.Enabled = true;
                _btnOpenPage.Enabled = !string.IsNullOrWhiteSpace(rel.ReleasePageUrl);
            }
            else
            {
                _lblTitle.Text = "当前已是最新版本";
                _pillVer.SetStatus("v" + _result.CurrentVersion + " 最新", Theme.AccentGreen);
                _pillVer.Location = new Point(pad + w - _pillVer.Width, S(17));
                _lblMeta.Text = string.Format("当前 v{0} | 远端最新 v{1} | 来源: {2}", _result.CurrentVersion, rel != null ? rel.Version : _result.CurrentVersion, _result.CheckedVia ?? "-");
                _txtNotes.Text = (rel != null && !string.IsNullOrWhiteSpace(rel.Notes))
                    ? ("当前版本更新说明：\r\n" + rel.Notes.Replace("\r\n", "\n").Replace("\n", "\r\n"))
                    : "你的晓夕洲GC检测工具已是最新版，无需更新。";
                _btnUpdate.Enabled = false;
                _btnSkip.Enabled = false;
                _btnOpenPage.Enabled = rel != null && !string.IsNullOrWhiteSpace(rel.ReleasePageUrl);
            }
        }

        private void OnSaveAndRecheck()
        {
            if (_isWorking) return;
            string raw = (_txtRepo.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                _cfg.CustomManifestUrl = AppUpdater.DefaultCustomManifestUrl;
                _cfg.GitHubRepo = AppUpdater.DefaultGitHubRepo;
            }
            else if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (raw.IndexOf("github.com/", StringComparison.OrdinalIgnoreCase) >= 0 && !raw.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    _cfg.GitHubRepo = AppUpdater.NormalizeRepoSlug(raw);
                    _cfg.CustomManifestUrl = "";
                }
                else
                {
                    _cfg.CustomManifestUrl = raw;
                }
            }
            else
            {
                _cfg.GitHubRepo = AppUpdater.NormalizeRepoSlug(raw);
                _cfg.CustomManifestUrl = "";
            }
            AppUpdater.SaveConfig(_cfg);

            _isWorking = true;
            _btnRecheck.Enabled = false;
            _btnUpdate.Enabled = false;
            _result = null;
            RenderState();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            Task.Run(() => AppUpdater.CheckForUpdate(_cfg, ct)).ContinueWith(t =>
            {
                if (IsDisposed) return;
                BeginInvoke((Action)(() =>
                {
                    _isWorking = false;
                    _btnRecheck.Enabled = true;
                    _result = t.IsFaulted
                        ? new UpdateCheckResult { Success = false, CurrentVersion = AppUpdater.CurrentVersion, ErrorMessage = t.Exception != null ? t.Exception.GetBaseException().Message : "检查失败" }
                        : t.Result;
                    RenderState();
                }));
            });
        }

        private void OnStartDownloadAndApply()
        {
            if (_isWorking || _result == null || !_result.HasUpdate || _result.Release == null) return;
            _isWorking = true;
            _btnUpdate.Enabled = false;
            _btnRecheck.Enabled = false;
            _btnSkip.Enabled = false;
            _btnClose.Text = "取消";
            _bar.Value = 0;

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            var rel = _result.Release;

            Task.Run(() =>
            {
                return AppUpdater.DownloadAndVerifyToTempExe(rel, _cfg, (done, total, msg) =>
                {
                    if (IsDisposed) return;
                    try
                    {
                        BeginInvoke((Action)(() =>
                        {
                            _lblProgress.Text = msg;
                            if (total > 0)
                            {
                                int pct = (int)Math.Max(0, Math.Min(100, (done * 100L) / total));
                                _bar.Value = pct;
                            }
                        }));
                    }
                    catch { }
                }, ct);
            }).ContinueWith(t =>
            {
                if (IsDisposed) return;
                BeginInvoke((Action)(() =>
                {
                    if (t.IsCanceled || (t.IsFaulted && t.Exception != null && t.Exception.GetBaseException() is OperationCanceledException))
                    {
                        _isWorking = false;
                        _btnUpdate.Enabled = true;
                        _btnRecheck.Enabled = true;
                        _btnSkip.Enabled = true;
                        _btnClose.Text = "关闭";
                        _lblProgress.Text = "已取消更新下载。";
                        return;
                    }
                    if (t.IsFaulted)
                    {
                        _isWorking = false;
                        _btnUpdate.Enabled = true;
                        _btnRecheck.Enabled = true;
                        _btnSkip.Enabled = true;
                        _btnClose.Text = "关闭";
                        string err = t.Exception != null ? t.Exception.GetBaseException().Message : "下载失败";
                        _lblProgress.Text = "更新失败：" + err;
                        MessageBox.Show(this, err, "更新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    string newExePath = t.Result;
                    _bar.Value = 100;
                    _lblProgress.Text = "SHA-256 校验通过，正在替换并重启软件...";
                    try
                    {
                        AppUpdater.LaunchSelfReplaceAndExit(newExePath, _beforeExitCleanup);
                    }
                    catch (Exception ex)
                    {
                        _isWorking = false;
                        _btnUpdate.Enabled = true;
                        _btnRecheck.Enabled = true;
                        _btnClose.Text = "关闭";
                        _lblProgress.Text = "启动替换程序失败：" + ex.Message;
                        MessageBox.Show(this, "无法启动自动替换程序（如果拒绝了管理员权限提示，请重试或手动下载）：\r\n" + ex.Message, "更新提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }));
            });
        }
    }
}

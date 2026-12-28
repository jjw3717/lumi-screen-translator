using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Lumi
{
    internal sealed class UpdateReleaseInfo
    {
        internal readonly string TagName;
        internal readonly Version ParsedVersion;
        internal readonly string ReleaseName;
        internal readonly string Body;
        internal readonly string HtmlUrl;
        internal readonly string AssetName;
        internal readonly string AssetApiUrl;
        internal readonly string AssetBrowserUrl;
        internal readonly long AssetSizeBytes;
        internal readonly string AssetSha256; // GitHub 이 올라온 파일로 계산해 알려 주는 값(없으면 빈 글)

        internal UpdateReleaseInfo(string tagName, Version parsedVersion, string releaseName, string body,
            string htmlUrl, string assetName, string assetApiUrl, string assetBrowserUrl, long assetSizeBytes, string assetSha256 = "")
        {
            AssetSha256 = assetSha256 ?? "";
            TagName = tagName ?? "";
            ParsedVersion = parsedVersion;
            ReleaseName = releaseName ?? "";
            Body = body ?? "";
            HtmlUrl = htmlUrl ?? "";
            AssetName = assetName ?? "";
            AssetApiUrl = assetApiUrl ?? "";
            AssetBrowserUrl = assetBrowserUrl ?? "";
            AssetSizeBytes = assetSizeBytes;
        }
    }

    // Checks GitHub Releases (the public repository by default; a private one with a Personal Access Token)
    // and safely self-patches the app directory while preserving user settings, dictionary, and cache.
    internal static class UpdateManager
    {
        private const string DefaultUserAgent = "Lumi-Overlay-Updater/5.3";

        internal static Version CurrentVersion
        {
            get { return typeof(Program).Assembly.GetName().Version; }
        }

        internal static bool IsNewerVersion(Version remote, Version local)
        {
            if (remote == null) return false;
            if (local == null) return true;
            Version r = NormalizeVersion(remote);
            Version l = NormalizeVersion(local);
            return r > l;
        }

        private static Version NormalizeVersion(Version v)
        {
            return new Version(
                Math.Max(0, v.Major),
                Math.Max(0, v.Minor),
                Math.Max(0, v.Build),
                Math.Max(0, v.Revision));
        }

        internal static Version ParseTagVersion(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;
            string clean = tag.Trim();
            if (clean.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                clean = clean.Substring(1);
            int dash = clean.IndexOf('-');
            if (dash > 0) clean = clean.Substring(0, dash);
            Version parsed;
            return Version.TryParse(clean, out parsed) ? parsed : null;
        }

        internal static UpdateReleaseInfo ParseReleaseJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            var serializer = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            var root = serializer.DeserializeObject(json) as Dictionary<string, object>;
            if (root == null) return null;

            string tag = ReadStr(root, "tag_name");
            Version ver = ParseTagVersion(tag);
            if (ver == null) return null;

            string name = ReadStr(root, "name");
            string body = ReadStr(root, "body");
            string htmlUrl = ReadStr(root, "html_url");

            string assetName = "";
            string assetApiUrl = "";
            string assetBrowserUrl = "";
            string assetSha256 = "";
            long assetSize = 0;

            object assetsObj;
            if (root.TryGetValue("assets", out assetsObj))
            {
                var assets = assetsObj as IEnumerable;
                if (assets != null)
                {
                    foreach (object itemObj in assets)
                    {
                        var asset = itemObj as Dictionary<string, object>;
                        if (asset == null) continue;
                        string aName = ReadStr(asset, "name");
                        if (!aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                        assetName = aName;
                        assetApiUrl = ReadStr(asset, "url");
                        assetBrowserUrl = ReadStr(asset, "browser_download_url");
                        assetSize = ReadLong(asset, "size");
                        assetSha256 = Sha256Digest.Match(ReadStr(asset, "digest")).Groups[1].Value;
                        if (aName.IndexOf("Lumi", StringComparison.OrdinalIgnoreCase) >= 0) break;
                    }
                }
            }

            return new UpdateReleaseInfo(tag, ver, name, body, htmlUrl, assetName, assetApiUrl, assetBrowserUrl, assetSize, assetSha256);
        }

        internal static UpdateReleaseInfo CheckLatestRelease(string repo, string token, out string errorMessage)
        {
            errorMessage = "";
            string cleanRepo = NormalizeRepo(repo);
            if (string.IsNullOrEmpty(cleanRepo))
            {
                errorMessage = "GitHub 저장소 주소(소유자/저장소이름)를 [환경설정 → 앱 · 업데이트]의 저장소 칸에 입력해 주세요.";
                return null;
            }

            token = TokenFor(cleanRepo, token);
            EnableTls12();
            string apiUrl = "https://api.github.com/repos/" + cleanRepo + "/releases/latest";
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(apiUrl);
                req.Method = "GET";
                req.UserAgent = DefaultUserAgent;
                req.Accept = "application/vnd.github+json";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                if (!string.IsNullOrWhiteSpace(token))
                    req.Headers[HttpRequestHeader.Authorization] = "Bearer " + token.Trim();

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (Stream st = resp.GetResponseStream())
                using (var reader = new StreamReader(st, Encoding.UTF8))
                {
                    string json = reader.ReadToEnd();
                    UpdateReleaseInfo info = ParseReleaseJson(json);
                    if (info == null)
                    {
                        errorMessage = "릴리즈 버전 정보를 해석하지 못했습니다.";
                        return null;
                    }
                    return info;
                }
            }
            catch (WebException wex)
            {
                var httpResp = wex.Response as HttpWebResponse;
                if (httpResp != null)
                {
                    int code = (int)httpResp.StatusCode;
                    if (code == 429 || (code == 403 && httpResp.Headers["X-RateLimit-Remaining"] == "0"))
                        errorMessage = "GitHub 이 잠시 요청을 받지 않습니다(" + code + ", 시간당 확인 횟수 넘음). 한 시간쯤 뒤에 다시 시도해 주세요.";
                    else if (code == 401 || code == 403)
                        errorMessage = "GitHub 이 접속을 막았습니다(" + code + "). 토큰을 넣어 두었다면 기한이 지났거나 권한이 없는 것일 수 있습니다.";
                    else if (code == 404)
                        errorMessage = "저장소나 올라온 버전을 찾을 수 없습니다(404): " + cleanRepo + "\n저장소 주소가 맞는지 확인해 주세요. 비공개 저장소라면 읽을 수 있는 토큰이 필요합니다.";
                    else
                        errorMessage = "GitHub API 오류 (HTTP " + code + ")";
                }
                else
                {
                    errorMessage = "네트워크 연결 오류: " + wex.Message;
                }
                return null;
            }
            catch (Exception ex)
            {
                errorMessage = "업데이트 확인 오류: " + ex.Message;
                return null;
            }
        }

        internal static bool DownloadAndStagePatch(UpdateReleaseInfo info, string token, string appDirectory,
            Action<string> progress, out string scriptPath, out string errorMessage)
        {
            scriptPath = "";
            errorMessage = "";
            if (info == null)
            {
                errorMessage = "유효한 업데이트 정보가 없습니다.";
                return false;
            }

            token = TokenFor(info.AssetBrowserUrl, token);
            bool hasToken = !string.IsNullOrWhiteSpace(token);
            string downloadUrl = (hasToken && !string.IsNullOrEmpty(info.AssetApiUrl))
                ? info.AssetApiUrl
                : (!string.IsNullOrEmpty(info.AssetBrowserUrl) ? info.AssetBrowserUrl : info.AssetApiUrl);

            if (string.IsNullOrEmpty(downloadUrl))
            {
                errorMessage = "릴리즈에 첨부된 ZIP 패키지 파일이 없습니다.";
                return false;
            }

            // v6.0.4 덮어쓸 수 없는 자리면 내려받기 전에 알린다(예전에는 다 받아 루미를 끈 뒤에야 조용히 실패했다)
            if (!Settings.IsDirectoryWritable(appDirectory))
            {
                errorMessage = "루미가 있는 폴더에 파일을 쓸 수 없어 업데이트하지 않았습니다. 루미 폴더를 쓸 수 있는 곳(예: 바탕 화면)으로 옮긴 뒤 다시 시도해 주세요.";
                return false;
            }

            EnableTls12();
            DiscardOldStages();
            string stageDir = null;
            try
            {
                stageDir = Path.Combine(Path.GetTempPath(), "LumiAutoPatch_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageDir); // 임시 폴더를 쓸 수 없는 PC 에서도 까닭을 알린다
                string zipPath = Path.Combine(stageDir, string.IsNullOrEmpty(info.AssetName) ? "update.zip" : info.AssetName);
                if (progress != null) progress("최신 패키지 다운로드 중 (" + info.TagName + ")...");
                DownloadAsset(downloadUrl, token, zipPath, info.AssetSizeBytes, progress);

                var fi = new FileInfo(zipPath);
                if (!fi.Exists || fi.Length < 10240)
                {
                    errorMessage = "다운로드된 패키지가 비어 있거나 손상되었습니다.";
                    DiscardStage(stageDir);
                    return false;
                }
                // GitHub 에 적힌 크기와 받은 크기가 다르면 중간에 끊긴 것으로 보고 쓰지 않는다
                if (info.AssetSizeBytes > 0 && fi.Length != info.AssetSizeBytes)
                {
                    errorMessage = string.Format("다운로드 크기가 맞지 않습니다 (받은 {0:N0} 바이트 / 원래 {1:N0} 바이트). 다시 시도해 주세요.",
                        fi.Length, info.AssetSizeBytes);
                    DiscardStage(stageDir);
                    return false;
                }
                // v6.1.0 GitHub 이 알려 준 SHA-256 과 다르면 받는 길에 상하거나 바뀐 파일이므로 쓰지 않는다
                if (info.AssetSha256.Length > 0 && !string.Equals(FileSha256(zipPath), info.AssetSha256, StringComparison.OrdinalIgnoreCase))
                {
                    errorMessage = "받은 파일이 GitHub 에 올라온 파일과 다릅니다(SHA-256 이 맞지 않음). 업데이트하지 않았습니다. 잠시 뒤 다시 시도해 주세요.";
                    DiscardStage(stageDir);
                    return false;
                }

                scriptPath = Path.Combine(stageDir, "apply_update.ps1");
                int pid = Process.GetCurrentProcess().Id;
                string ps = BuildApplyScript(pid, zipPath, stageDir, appDirectory);
                File.WriteAllText(scriptPath, ps, new UTF8Encoding(true));
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = "패키지 다운로드 실패: " + ex.Message;
                DiscardStage(stageDir);
                return false;
            }
        }

        internal static string FileSha256(string path)
        {
            using (var sha = new SHA256CryptoServiceProvider())
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }

        // v6.1.0 기본 공개 저장소에는 토큰을 보내지 않는다. 지운 토큰을 보내면 공개 저장소도 401 로 막힌다
        internal static string TokenFor(string address, string token)
        {
            return string.Equals(NormalizeRepo(address), Settings.DefaultGitHubRepo, StringComparison.OrdinalIgnoreCase) ? "" : token;
        }

        // 받아 둔 업데이트 묶음(수백 MB)을 지운다. 경로는 DownloadAndStagePatch 가 만든 폴더 또는 그 안의 스크립트
        internal static void DiscardStage(string stageDirOrScript)
        {
            if (string.IsNullOrEmpty(stageDirOrScript)) return;
            string dir = stageDirOrScript.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(stageDirOrScript) : stageDirOrScript;
            if (string.IsNullOrEmpty(dir) || !Path.GetFileName(dir).StartsWith("LumiAutoPatch_", StringComparison.Ordinal)) return;
            try { Directory.Delete(dir, true); } catch { }
        }

        // 받는 동안 루미를 꺼서 남은 예전 묶음. 되돌리기에 실패해 일부러 남겨 둔 것(backup 폴더가 있음)은 그대로 둔다
        private static void DiscardOldStages()
        {
            try
            {
                foreach (string dir in Directory.GetDirectories(Path.GetTempPath(), "LumiAutoPatch_*"))
                    if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddDays(-1) && !Directory.Exists(Path.Combine(dir, "backup")))
                        DiscardStage(dir);
            }
            catch { }
        }

        internal const string StartedMarkName = "started";

        // v6.0.4 업데이트 도우미(PowerShell)를 띄우고, 정말 돌기 시작했는지 확인한다(스크립트가 맨 처음에 started 파일을 남긴다).
        //  스크립트 실행을 막아 둔 PC 에서는 도우미가 바로 끝난다. 예전에는 그래도 루미를 꺼서, 루미가 꺼진 채 다시 켜지지 않았다.
        //  true 일 때만 루미를 끈다. 최대 20초 기다리므로 화면 스레드에서 부르지 않는다.
        internal static bool LaunchStagedPatch(string scriptPath, out string errorMessage)
        {
            errorMessage = "";
            string reason = "";
            if (!string.IsNullOrEmpty(scriptPath) && File.Exists(scriptPath))
            {
                string mark = Path.Combine(Path.GetDirectoryName(scriptPath), StartedMarkName);
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using (Process helper = Process.Start(psi))
                    {
                        int begin = Environment.TickCount;
                        while (unchecked(Environment.TickCount - begin) < 20000)
                        {
                            if (File.Exists(mark)) return true;
                            if (helper.WaitForExit(100)) break;
                        }
                        if (File.Exists(mark)) return true;
                        try { if (!helper.HasExited) helper.Kill(); } catch { }
                    }
                }
                catch (Exception ex) { reason = " (" + ex.Message + ")"; }
            }
            DiscardStage(scriptPath);
            errorMessage = "업데이트 도우미(PowerShell)가 시작되지 않아 업데이트하지 않았습니다. 지금 버전을 그대로 씁니다" + reason + ".\n" +
                "이 PC 에서 스크립트 실행이 막혀 있을 수 있습니다. 그때는 GitHub 릴리스의 ZIP 을 받아 루미를 끈 뒤 직접 덮어써 주세요.";
            return false;
        }

        // 지난 업데이트가 실패했으면 그 까닭. 한 번 읽으면 지운다. 없으면 null
        internal static string TakeFailureNote()
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumi", "update-failed.txt");
                if (!File.Exists(path)) return null;
                string note = File.ReadAllText(path, Encoding.UTF8).Trim();
                File.Delete(path);
                return note.Length == 0 ? null : note;
            }
            catch { return null; }
        }

        private static void DownloadAsset(string url, string token, string destPath, long expectedBytes, Action<string> progress)
        {
            // GitHub private release assets redirect from api.github.com -> objects.githubusercontent.com (signed S3 URL).
            // S3 rejects extra Authorization headers, so handle the 302 redirect cleanly without forwarding Bearer token to S3.
            string currentUrl = url;
            bool sendAuth = !string.IsNullOrWhiteSpace(token);

            for (int hop = 0; hop < 5; hop++)
            {
                var req = (HttpWebRequest)WebRequest.Create(currentUrl);
                req.Method = "GET";
                req.UserAgent = DefaultUserAgent;
                req.AllowAutoRedirect = false;
                req.Timeout = 60000;
                req.ReadWriteTimeout = 60000;
                if (sendAuth)
                {
                    req.Accept = "application/octet-stream";
                    req.Headers[HttpRequestHeader.Authorization] = "Bearer " + token.Trim();
                }

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    if (code >= 300 && code < 400)
                    {
                        string next = resp.Headers["Location"];
                        if (string.IsNullOrEmpty(next))
                            throw new IOException("Redirect location missing.");
                        currentUrl = next;
                        // 토큰은 주소의 '호스트'가 정확히 api.github.com 일 때만 붙인다 (주소 글자 어딘가에 들어 있는 것으로는 안 붙임)
                        Uri nextUri;
                        sendAuth = !string.IsNullOrWhiteSpace(token) &&
                            Uri.TryCreate(next, UriKind.Absolute, out nextUri) &&
                            nextUri.Scheme == Uri.UriSchemeHttps &&
                            string.Equals(nextUri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }

                    long total = resp.ContentLength > 0 ? resp.ContentLength : expectedBytes;
                    using (Stream input = resp.GetResponseStream())
                    using (var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        byte[] buf = new byte[65536];
                        long downloaded = 0;
                        int lastPct = -1;
                        int read;
                        while ((read = input.Read(buf, 0, buf.Length)) > 0)
                        {
                            output.Write(buf, 0, read);
                            downloaded += read;
                            if (progress != null && total > 0)
                            {
                                int pct = (int)Math.Min(100, (downloaded * 100L) / total);
                                if (pct >= lastPct + 5 || pct == 100)
                                {
                                    lastPct = pct;
                                    progress(string.Format("다운로드 중... {0}% ({1:0.0} / {2:0.0} MB)",
                                        pct, downloaded / 1048576.0, total / 1048576.0));
                                }
                            }
                        }
                    }
                    return;
                }
            }
            throw new IOException("Too many redirects while downloading release asset.");
        }

        // 업데이트 적용 스크립트 (숨은 PowerShell 창에서 돈다)
        // 1) 이전 루미가 끝날 때까지 최대 30초 기다림 (안 끝나면 아무것도 바꾸지 않음)
        // 2) 압축 안에 Lumi.exe 가 있는지 확인
        // 3) 덮어쓸 파일을 먼저 백업 → 하나씩 복사(잠겨 있으면 5번까지 다시 시도)
        // 4) 중간에 실패하면 백업으로 되돌림
        // 5) 성공이든 실패든 마지막에 루미를 다시 켬, 결과는 %LOCALAPPDATA%\Lumi\update-log.txt 에 남김
        //    실패한 까닭은 update-failed.txt 에도 적어 두고, 다시 켜진 루미가 알린다(TakeFailureNote)
        // v6.0.4 폴더 이름에 [ ] 나 ’ 가 있어도 되게 -LiteralPath 와 .NET 함수로만 파일을 다룬다
        //    (예전에는 [ ] 가 있으면 사용자 사전·용어집이 있는 줄 모르고 새 파일로 덮어쓸 수 있었다)
        internal static string BuildApplyScript(int parentPid, string zipPath, string stageDir, string appDirectory)
        {
            string cleanAppDir = appDirectory.TrimEnd('\\', '/');
            if (cleanAppDir.EndsWith(":", StringComparison.Ordinal)) cleanAppDir += "\\"; // 드라이브 바로 아래(E:\)에 풀어 쓰는 경우. "E:" 는 그 드라이브의 '지금 폴더'를 뜻한다
            const string template = @"$ErrorActionPreference = 'Stop'
$parentPid = {{PID}}
$zipPath = '{{ZIP}}'
$stageDir = '{{STAGE}}'
$appDir = '{{APP}}'
$noteDir = [IO.Path]::Combine($env:LOCALAPPDATA, 'Lumi')
$logPath = [IO.Path]::Combine($noteDir, 'update-log.txt')
$notePath = [IO.Path]::Combine($noteDir, 'update-failed.txt')
try { [void][IO.Directory]::CreateDirectory($noteDir) } catch {}
function Write-UpdateLog([string]$msg) {
  try { Add-Content -LiteralPath $logPath -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $msg) -Encoding UTF8 } catch {}
}
function Write-FailureNote([string]$msg) {
  try { [IO.File]::WriteAllText($notePath, $msg, (New-Object Text.UTF8Encoding($false))) } catch {}
}
[IO.File]::WriteAllText([IO.Path]::Combine($stageDir, 'started'), '1')
Write-UpdateLog ('업데이트 시작: ' + $zipPath)

for ($i = 0; $i -lt 60; $i++) {
  if (-not (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) { break }
  Start-Sleep -Milliseconds 500
}
if (Get-Process -Id $parentPid -ErrorAction SilentlyContinue) {
  Write-UpdateLog '이전 루미가 30초 안에 끝나지 않아 업데이트하지 않음'
  Write-FailureNote '이전 루미가 30초 안에 끝나지 않아 업데이트하지 않았습니다. 다시 시도해 주세요.'
  Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
  exit 1
}
Start-Sleep -Milliseconds 450

$exe = [IO.Path]::Combine($appDir, 'Lumi.exe')
$backupDir = [IO.Path]::Combine($stageDir, 'backup')
$touched = New-Object System.Collections.Generic.List[string]
$clean = $false
try {
  $extractDir = [IO.Path]::Combine($stageDir, 'extracted')
  Expand-Archive -LiteralPath $zipPath -DestinationPath $extractDir -Force
  $srcDir = $extractDir
  if (-not [IO.File]::Exists([IO.Path]::Combine($srcDir, 'Lumi.exe'))) {
    $sub = Get-ChildItem -LiteralPath $extractDir -Directory | Select-Object -First 1
    if ($sub -and [IO.File]::Exists([IO.Path]::Combine($sub.FullName, 'Lumi.exe'))) { $srcDir = $sub.FullName }
  }
  if (-not [IO.File]::Exists([IO.Path]::Combine($srcDir, 'Lumi.exe'))) { throw '압축 파일 안에 Lumi.exe 가 없음' }
  $srcDir = (Resolve-Path -LiteralPath $srcDir).Path.TrimEnd('\')

  # 사용자 설정·사용자 사전·사용자 용어집·번역 기억·앱마다 영역 기억(v5.3.43)은 덮어쓰지 않는다
  $keep = @('settings.txt', 'user-phrases.tsv', 'user-glossary.tsv', 'translation-cache.tsv', 'region-memory.tsv')
  foreach ($f in $keep) {
    $dstFile = [IO.Path]::Combine($appDir, $f)
    $srcFile = [IO.Path]::Combine($srcDir, $f)
    if ([IO.File]::Exists($dstFile) -and [IO.File]::Exists($srcFile)) { Remove-Item -Force -LiteralPath $srcFile }
  }

  $files = @(Get-ChildItem -LiteralPath $srcDir -Recurse -File | Sort-Object { $_.Name -eq 'Lumi.exe' })
  foreach ($f in $files) {
    $rel = $f.FullName.Substring($srcDir.Length).TrimStart('\')
    $dst = [IO.Path]::Combine($appDir, $rel)
    if ([IO.File]::Exists($dst)) {
      $b = [IO.Path]::Combine($backupDir, $rel)
      [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($b))
      [IO.File]::Copy($dst, $b, $true)
    }
  }

  foreach ($f in $files) {
    $rel = $f.FullName.Substring($srcDir.Length).TrimStart('\')
    $dst = [IO.Path]::Combine($appDir, $rel)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dst))
    $touched.Add($rel)
    $done = $false
    for ($t = 0; ($t -lt 5) -and (-not $done); $t++) {
      try {
        if ([IO.File]::Exists($dst)) { [IO.File]::SetAttributes($dst, [IO.FileAttributes]::Normal) }
        [IO.File]::Copy($f.FullName, $dst, $true); $done = $true
      }
      catch { $why = $_.Exception.GetBaseException().Message; Start-Sleep -Milliseconds 800 }
    }
    if (-not $done) { throw ('복사 실패: ' + $rel + ' (' + $why + ')') }
  }
  $clean = $true
  Write-UpdateLog ('업데이트 완료: 파일 ' + $files.Count + '개')
}
catch {
  $reason = $_.Exception.GetBaseException().Message
  Write-UpdateLog ('업데이트 실패 → 되돌림: ' + $reason)
  $lost = New-Object System.Collections.Generic.List[string]
  foreach ($rel in $touched) {
    $b = [IO.Path]::Combine($backupDir, $rel)
    $dst = [IO.Path]::Combine($appDir, $rel)
    try {
      if ([IO.File]::Exists($b)) { [IO.File]::Copy($b, $dst, $true) }
      elseif ([IO.File]::Exists($dst)) { [IO.File]::Delete($dst) }
    } catch {
      # 복사 자체가 안 됐던 파일이면 원래 그대로이므로 괜찮다. 내용이 다를 때만 기록한다.
      $same = $false
      try { $same = [IO.File]::Exists($b) -and ((Get-FileHash -LiteralPath $b).Hash -eq (Get-FileHash -LiteralPath $dst).Hash) } catch {}
      if (-not $same) { $lost.Add($rel); Write-UpdateLog ('되돌리기 실패 (직접 확인 필요): ' + $rel) }
    }
  }
  if ($lost.Count -eq 0) {
    $clean = $true
    Write-FailureNote ('업데이트하지 못해 이전 버전으로 되돌렸습니다. 까닭: ' + $reason)
  } else {
    Write-FailureNote ('업데이트하지 못했고 파일 ' + $lost.Count + '개를 되돌리지 못했습니다(' + $lost[0] + ' 등). 릴리스 ZIP 을 받아 덮어써 주세요. 까닭: ' + $reason)
  }
}

if ([IO.File]::Exists($exe)) {
  try {
    $run = New-Object Diagnostics.ProcessStartInfo
    $run.FileName = $exe
    $run.WorkingDirectory = $appDir
    [void][Diagnostics.Process]::Start($run)
  } catch { Write-UpdateLog ('루미를 다시 켜지 못함: ' + $_.Exception.Message) }
}
Start-Sleep -Seconds 1
if ($clean) { Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue }
";
            return template
                .Replace("{{PID}}", parentPid.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Replace("{{ZIP}}", EscapePsSingle(zipPath))
                .Replace("{{STAGE}}", EscapePsSingle(stageDir))
                .Replace("{{APP}}", EscapePsSingle(cleanAppDir));
        }

        private static string EscapePsSingle(string value)
        {
            // PowerShell 은 ‘ ’ ‚ ‛ 도 작은따옴표로 읽는다
            return Regex.Replace(value ?? "", "['\u2018\u2019\u201A\u201B]", "$0$0");
        }

        internal static string NormalizeRepo(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            // 주소창에서 복사한 것도 받는다: https://github.com/owner/repo/releases, www.github.com/owner/repo, owner/repo.git
            Match m = RepoAddress.Match(raw.Trim());
            if (!m.Success || m.Groups[1].Value.EndsWith("github.com", StringComparison.OrdinalIgnoreCase)) return "";
            return m.Groups[1].Value + "/" + m.Groups[2].Value;
        }

        private static readonly Regex Sha256Digest = new Regex("^sha256:([0-9a-f]{64})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex RepoAddress = new Regex(
            @"^(?:https?://)?(?:www\.)?(?:github\.com/)?([\w.-]+)/([\w.-]+?)(?:\.git)?(?:[/?#].*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static void EnableTls12()
        {
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; }
            catch { }
        }

        private static string ReadStr(Dictionary<string, object> dict, string key)
        {
            object val;
            return dict.TryGetValue(key, out val) && val != null ? val.ToString() : "";
        }

        private static long ReadLong(Dictionary<string, object> dict, string key)
        {
            object val;
            if (!dict.TryGetValue(key, out val) || val == null) return 0;
            long num;
            return long.TryParse(val.ToString(), out num) ? num : 0;
        }
    }
}

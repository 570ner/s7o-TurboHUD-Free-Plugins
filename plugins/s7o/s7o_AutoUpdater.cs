using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Turbo.Plugins.Default;

namespace Turbo.Plugins.s7o
{
    public class s7o_AutoUpdater : BasePlugin, IAfterCollectHandler
    {
        private const string LatestReleaseUrl = "https://api.github.com/repos/570ner/s7o-TurboHUD-Free-Plugins/releases/latest";
        private const string ArchivePrefix = "plugins/s7o/";

        private enum UpdateState
        {
            Idle,
            Checking,
            Current,
            Available,
            AwaitingConfirmation,
            Downloading,
            PersistingVersion,
            Updated,
            Failed
        }

        private int _state;
        private int _startupCheckStarted;
        private volatile string _statusMessage;
        private volatile string _availableVersion;
        private volatile string _latestReleaseVersion;
        private volatile string _latestReleaseNotes;
        private volatile string _downloadUrl;
        private volatile string _expectedSha256;
        private InstallTransaction _pendingInstall;
        private volatile bool _forcedUpdate;
        private volatile bool _forceHadUpdate;

        public s7o_AutoUpdater()
        {
            Enabled = true;
            Order = -10000;
            _statusMessage = T("updates.status.checking", "Checking GitHub for updates...");
        }

        public string UpdateStatusText
        {
            get { return _statusMessage; }
        }

        public string LatestReleaseVersion
        {
            get { return _latestReleaseVersion; }
        }

        public string LatestReleaseNotes
        {
            get { return _latestReleaseNotes; }
        }

        public bool IsUpdateAvailable
        {
            get
            {
                UpdateState state = GetState();
                return state == UpdateState.Available || state == UpdateState.AwaitingConfirmation;
            }
        }

        public bool IsBusy
        {
            get
            {
                UpdateState state = GetState();
                return state == UpdateState.Checking ||
                    state == UpdateState.Downloading ||
                    state == UpdateState.PersistingVersion;
            }
        }

        public bool IsAwaitingConfirmation
        {
            get { return GetState() == UpdateState.AwaitingConfirmation; }
        }

        public override void Load(IController hud)
        {
            base.Load(hud);
            Enabled = true;
        }

        public void AfterCollect()
        {
            if (Interlocked.CompareExchange(ref _startupCheckStarted, 1, 0) == 0)
                BeginCheck(false);

            if (GetState() == UpdateState.PersistingVersion)
                PersistInstalledVersion();
        }

        public void RequestUpdateFromMenu()
        {
            RequestUpdateFromMenu(false);
        }

        public void RequestUpdateFromMenu(bool force)
        {
            UpdateState state = GetState();
            if (IsBusy || state == UpdateState.AwaitingConfirmation)
                return;

            if (force)
            {
                BeginCheck(true);
                return;
            }

            if (state == UpdateState.Available)
            {
                if (Interlocked.CompareExchange(
                    ref _state,
                    (int)UpdateState.AwaitingConfirmation,
                    (int)UpdateState.Available) == (int)UpdateState.Available)
                {
                    _forcedUpdate = false;
                    _statusMessage = TF("updates.status.install_prompt", "Install version v{0}? Confirm below.", _availableVersion);
                }
                return;
            }

            BeginCheck(false);
        }

        public void ConfirmUpdateFromMenu()
        {
            if (Interlocked.CompareExchange(
                ref _state,
                (int)UpdateState.Downloading,
                (int)UpdateState.AwaitingConfirmation) != (int)UpdateState.AwaitingConfirmation)
                return;

            _statusMessage = TF("updates.status.downloading", "Downloading version v{0}...", _availableVersion);
            if (!ThreadPool.QueueUserWorkItem(DownloadAndInstall))
            {
                _statusMessage = T("updates.status.download_start_failed", "Could not start the update download.");
                Interlocked.Exchange(ref _state, (int)UpdateState.Failed);
            }
        }

        public void CancelUpdateFromMenu()
        {
            bool forced = _forcedUpdate;
            UpdateState returnState = forced
                ? (_forceHadUpdate ? UpdateState.Available : UpdateState.Current)
                : UpdateState.Available;
            if (Interlocked.CompareExchange(
                ref _state,
                (int)returnState,
                (int)UpdateState.AwaitingConfirmation) != (int)UpdateState.AwaitingConfirmation)
                return;

            _statusMessage = forced
                ? T("updates.status.force_cancelled", "Forced update cancelled. Choose FORCE to try again.")
                : TF("updates.status.available", "Update v{0} is available.", _availableVersion);
            _forcedUpdate = false;
            _forceHadUpdate = false;
        }

        private void BeginCheck(bool force)
        {
            UpdateState state = GetState();
            if (state == UpdateState.Checking ||
                state == UpdateState.Downloading ||
                state == UpdateState.PersistingVersion ||
                state == UpdateState.AwaitingConfirmation)
                return;

            if (Interlocked.CompareExchange(ref _state, (int)UpdateState.Checking, (int)state) != (int)state)
                return;

            _forcedUpdate = force;
            _statusMessage = force
                ? T("updates.status.checking_force", "Checking latest release for forced reinstall...")
                : T("updates.status.checking", "Checking GitHub for updates...");
            if (!ThreadPool.QueueUserWorkItem(CheckForUpdates, force))
            {
                _statusMessage = T("updates.status.check_start_failed", "Could not start the release check.");
                Interlocked.Exchange(ref _state, (int)UpdateState.Failed);
            }
        }

        private void CheckForUpdates(object state)
        {
            bool force = state is bool && (bool)state;
            try
            {
                Version latestVersion;
                string downloadUrl;
                string expectedSha256;
                string releaseNotes;
                ReadLatestRelease(out latestVersion, out downloadUrl, out expectedSha256, out releaseNotes);

                Version installedVersion;
                if (!Version.TryParse(GetInstalledVersion(), out installedVersion))
                    throw new InvalidDataException("S7O_VERSION in the HUD Menu settings is invalid.");

                _availableVersion = latestVersion.ToString();
                _latestReleaseVersion = _availableVersion;
                _latestReleaseNotes = releaseNotes;
                _downloadUrl = downloadUrl;
                _expectedSha256 = expectedSha256;
                _forceHadUpdate = latestVersion > installedVersion;

                if (force)
                {
                    _forcedUpdate = true;
                    _statusMessage = TF("updates.status.force_prompt", "Reinstall version v{0}? Confirm below.", _availableVersion);
                    Interlocked.Exchange(ref _state, (int)UpdateState.AwaitingConfirmation);
                }
                else if (latestVersion > installedVersion)
                {
                    _forcedUpdate = false;
                    _statusMessage = TF("updates.status.available", "Update v{0} is available.", _availableVersion);
                    Interlocked.Exchange(ref _state, (int)UpdateState.Available);
                }
                else
                {
                    _forcedUpdate = false;
                    _statusMessage = TF("updates.status.current", "Already on the latest version (v{0}).", installedVersion);
                    Interlocked.Exchange(ref _state, (int)UpdateState.Current);
                }
            }
            catch (Exception ex)
            {
                _statusMessage = TF("updates.status.check_failed", "Update check failed: {0}", ex.Message);
                Interlocked.Exchange(ref _state, (int)UpdateState.Failed);
            }
        }

        private static void ReadLatestRelease(
            out Version version,
            out string downloadUrl,
            out string expectedSha256,
            out string releaseNotes)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string releaseJson;
            using (var client = new TimeoutWebClient())
            {
                client.Headers[HttpRequestHeader.UserAgent] = "s7o-TurboHUD-AutoUpdater";
                client.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                client.Encoding = Encoding.UTF8;
                releaseJson = client.DownloadString(LatestReleaseUrl);
            }

            Match tag = Regex.Match(releaseJson, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"");
            Match versionMatch = Regex.Match(tag.Success ? tag.Groups[1].Value : string.Empty,
                @"^v?(\d+(?:\.\d+){1,3})$");
            if (!versionMatch.Success || !Version.TryParse(versionMatch.Groups[1].Value, out version))
                throw new InvalidDataException("The latest GitHub release has an invalid version tag.");

            Match asset = Regex.Match(releaseJson, "\"name\"\\s*:\\s*\"(s7o_Plugins_v[^\"]+\\.zip)\"");
            if (!asset.Success)
                throw new InvalidDataException("The s7o ZIP asset was not found in the latest release.");

            string assetJson = releaseJson.Substring(asset.Index);
            Match urlMatch = Regex.Match(assetJson, "\"browser_download_url\"\\s*:\\s*\"([^\"]+)\"");
            Uri uri;
            if (!urlMatch.Success ||
                !Uri.TryCreate(urlMatch.Groups[1].Value, UriKind.Absolute, out uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The release asset URL is not valid.");

            Match digest = Regex.Match(assetJson, "\"digest\"\\s*:\\s*\"sha256:([a-fA-F0-9]{64})\"");
            downloadUrl = uri.AbsoluteUri;
            expectedSha256 = digest.Success ? digest.Groups[1].Value : null;

            Match body = Regex.Match(releaseJson, "\"body\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
            releaseNotes = body.Success ? DecodeJsonString(body.Groups[1].Value) : string.Empty;
        }

        private static string DecodeJsonString(string value)
        {
            var result = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char current = value[i];
                if (current != '\\')
                {
                    result.Append(current);
                    continue;
                }

                if (++i >= value.Length)
                    throw new InvalidDataException("The GitHub release notes contain an incomplete escape sequence.");

                switch (value[i])
                {
                    case '"': result.Append('"'); break;
                    case '\\': result.Append('\\'); break;
                    case '/': result.Append('/'); break;
                    case 'b': result.Append('\b'); break;
                    case 'f': result.Append('\f'); break;
                    case 'n': result.Append('\n'); break;
                    case 'r': result.Append('\r'); break;
                    case 't': result.Append('\t'); break;
                    case 'u':
                        if (i + 4 >= value.Length)
                            throw new InvalidDataException("The GitHub release notes contain an incomplete Unicode escape.");
                        int codePoint;
                        if (!int.TryParse(value.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out codePoint))
                            throw new InvalidDataException("The GitHub release notes contain an invalid Unicode escape.");
                        result.Append((char)codePoint);
                        i += 4;
                        break;
                    default:
                        throw new InvalidDataException("The GitHub release notes contain an invalid escape sequence.");
                }
            }

            return result.ToString();
        }

        private void DownloadAndInstall(object state)
        {
            string archivePath = null;
            InstallTransaction install = null;
            try
            {
                archivePath = Path.Combine(Path.GetTempPath(), "s7o_plugins_" + Guid.NewGuid().ToString("N") + ".zip");
                using (var client = new TimeoutWebClient())
                    client.DownloadFile(new Uri(_downloadUrl), archivePath);

                if (!string.IsNullOrEmpty(_expectedSha256) &&
                    !string.Equals(ComputeSha256(archivePath), _expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The downloaded archive failed its SHA-256 check.");

                install = new InstallTransaction(AppDomain.CurrentDomain.BaseDirectory, _availableVersion);
                install.Prepare(archivePath);
                install.Apply();
                Interlocked.Exchange(ref _pendingInstall, install);
                _statusMessage = TF(
                    "updates.status.saving_version",
                    "Release v{0} installed; existing INI files were preserved. Saving version...",
                    _availableVersion);
                Interlocked.Exchange(ref _state, (int)UpdateState.PersistingVersion);
            }
            catch (Exception ex)
            {
                FailInstall(install, ex);
            }
            finally
            {
                if (archivePath != null && File.Exists(archivePath))
                {
                    try
                    {
                        File.Delete(archivePath);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        _statusMessage += " " + TF("updates.status.cleanup_failed", "Temporary archive cleanup failed: {0}", ex.Message);
                    }
                }
            }
        }

        private static void ExtractS7oFiles(string archivePath, string stagingDirectory)
        {
            Type zipFileType = GetZipFileType();
            MethodInfo openRead = zipFileType.GetMethod("OpenRead", new[] { typeof(string) });
            if (openRead == null)
                throw new InvalidOperationException("The .NET runtime does not provide ZIP archive reading.");

            object archive = openRead.Invoke(null, new object[] { archivePath });
            using (archive as IDisposable)
            {
                var entries = archive?.GetType().GetProperty("Entries")?.GetValue(archive, null) as IEnumerable;
                if (entries == null)
                    throw new InvalidDataException("The release archive has no readable file list.");

                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object entry in entries)
                {
                    string name = entry.GetType().GetProperty("FullName")?.GetValue(entry, null) as string;
                    string normalized = name?.Replace('\\', '/');
                    if (normalized == null || !normalized.StartsWith(ArchivePrefix, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string relative = normalized.Substring(ArchivePrefix.Length);
                    if (relative.Length == 0 || relative.EndsWith("/", StringComparison.Ordinal))
                        continue;

                    foreach (string segment in relative.Split('/'))
                    {
                        if (segment.Length == 0 || segment.EndsWith(".", StringComparison.Ordinal) ||
                            segment.EndsWith(" ", StringComparison.Ordinal) ||
                            segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                            Regex.IsMatch(segment, @"^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase))
                            throw new InvalidDataException("The archive contains an invalid destination path.");
                    }

                    if (!paths.Add(relative))
                        throw new InvalidDataException("The archive repeats a destination path.");

                    string destination = Path.Combine(stagingDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    using (var source = entry.GetType().GetMethod("Open", Type.EmptyTypes)?.Invoke(entry, null) as Stream)
                    {
                        if (source == null)
                            throw new InvalidDataException("A release archive entry could not be opened.");
                        using (var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            source.CopyTo(target);
                    }
                }
            }
        }

        private sealed class InstallTransaction
        {
            private sealed class FileUpdate
            {
                public string Source;
                public string Destination;
                public string Backup;
                public bool AttemptedReplacement;
                public bool Created;
            }

            private readonly string _baseDirectory, _plugins, _target, _work, _stage;
            private readonly List<FileUpdate> _files = new List<FileUpdate>();
            private readonly List<string> _createdDirectories = new List<string>();
            public readonly string Version;

            public InstallTransaction(string baseDirectory, string version)
            {
                _baseDirectory = Path.GetFullPath(baseDirectory);
                _plugins = Path.Combine(_baseDirectory, "plugins");
                _target = Path.Combine(_plugins, "s7o");
                _work = Path.Combine(_baseDirectory, ".s7o-update-" + Guid.NewGuid().ToString("N"));
                _stage = Path.Combine(_work, "staged");
                Version = version;
            }

            public void Prepare(string archivePath)
            {
                CheckDirectory(_baseDirectory);
                CheckDirectory(_plugins);
                CheckDirectory(_target);
                Directory.CreateDirectory(_stage);
                ExtractS7oFiles(archivePath, _stage);

                if (!File.Exists(Path.Combine(_stage, "s7o_AutoUpdater.cs")) ||
                    !File.Exists(Path.Combine(_stage, "s7o_HUD_MENU.cs")))
                    throw new InvalidDataException("The release is missing the updater or its matching HUD Menu. Install that release manually.");

                string[] sources = Directory.GetFiles(_stage, "*", SearchOption.AllDirectories);
                Array.Sort(sources, StringComparer.OrdinalIgnoreCase);
                foreach (string source in sources)
                {
                    string relative = source.Substring(_stage.Length + 1);
                    if (relative.EndsWith(".override.txt", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string destination = Path.Combine(_target, relative);
                    CheckDestinationParents(destination);
                    var attributes = ReadAttributes(destination);
                    if (attributes.HasValue && relative.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if ((attributes.GetValueOrDefault() & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                        throw new IOException("Cannot replace a directory or linked file at " + destination);

                    var file = new FileUpdate { Source = source, Destination = destination };
                    if (attributes.HasValue)
                    {
                        file.Backup = Path.Combine(_work, "backup", relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(file.Backup));
                        File.Copy(destination, file.Backup);
                    }
                    _files.Add(file);
                }
            }

            public void Apply()
            {
                foreach (var file in _files)
                {
                    CheckDestinationParents(file.Destination);
                    CreateParents(Path.GetDirectoryName(file.Destination));
                    if (file.Backup != null)
                    {
                        if ((ReadAttributes(file.Destination).GetValueOrDefault() & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("The update destination became a linked file.");
                        file.AttemptedReplacement = true;
                        File.Replace(file.Source, file.Destination, null);
                    }
                    else
                    {
                        File.Move(file.Source, file.Destination);
                        file.Created = true;
                    }
                }
            }

            public string Rollback()
            {
                var errors = new List<string>();
                for (int i = _files.Count - 1; i >= 0; i--)
                {
                    var file = _files[i];
                    if (!file.AttemptedReplacement && !file.Created)
                        continue;

                    try
                    {
                        CheckDestinationParents(file.Destination);
                        var attributes = ReadAttributes(file.Destination);
                        if ((attributes.GetValueOrDefault() & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                            throw new IOException("The update destination is no longer a regular file.");

                        if (file.Created)
                            File.Delete(file.Destination);
                        else if (!attributes.HasValue)
                            File.Move(file.Backup, file.Destination);
                        else if (File.Exists(file.Source) &&
                            string.Equals(ComputeSha256(file.Backup), ComputeSha256(file.Destination), StringComparison.Ordinal))
                            continue; // The failed replacement left the original in place.
                        else
                            File.Replace(file.Backup, file.Destination, null);
                    }
                    catch (Exception ex)
                    {
                        errors.Add(Path.GetFileName(file.Destination) + " - " + ex.Message);
                    }
                }

                for (int i = _createdDirectories.Count - 1; i >= 0; i--)
                {
                    string directory = _createdDirectories[i];
                    try
                    {
                        CheckDestinationParents(directory);
                        CheckDirectory(directory);
                        if (Directory.Exists(directory) && Directory.GetFileSystemEntries(directory).Length == 0)
                            Directory.Delete(directory);
                    }
                    catch (Exception ex)
                    {
                        errors.Add(Path.GetFileName(directory) + " - " + ex.Message);
                    }
                }

                if (errors.Count != 0)
                    return "Rollback incomplete. Recovery files are at " + _work + ". " + string.Join(" | ", errors);
                Cleanup();
                return null;
            }

            public void Cleanup()
            {
                try
                {
                    if (Directory.Exists(_work))
                        Directory.Delete(_work, true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // The update outcome does not depend on removing its work directory.
                }
            }

            private void CheckDestinationParents(string destination)
            {
                for (string directory = Path.GetDirectoryName(destination);
                     !string.Equals(directory?.TrimEnd(Path.DirectorySeparatorChar),
                         _baseDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
                     directory = Path.GetDirectoryName(directory))
                {
                    if (directory == null)
                        throw new IOException("The update destination is outside the FreeHUD directory.");
                    CheckDirectory(directory);
                }
            }

            private void CreateParents(string directory)
            {
                if (Directory.Exists(directory))
                    return;
                CreateParents(Path.GetDirectoryName(directory));
                Directory.CreateDirectory(directory);
                _createdDirectories.Add(directory);
            }

            private static void CheckDirectory(string path)
            {
                var attributes = ReadAttributes(path);
                if (attributes.HasValue && ((attributes.Value & FileAttributes.Directory) == 0 ||
                    (attributes.Value & FileAttributes.ReparsePoint) != 0))
                    throw new IOException("The update destination must be a regular directory - " + path);
            }

            private static FileAttributes? ReadAttributes(string path)
            {
                try { return File.GetAttributes(path); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
            }
        }

        private static Type GetZipFileType()
        {
            Type zipFileType = Type.GetType(
                "System.IO.Compression.ZipFile, System.IO.Compression.FileSystem",
                false);
            if (zipFileType != null)
                return zipFileType;

            string assemblyPath = Path.Combine(
                RuntimeEnvironment.GetRuntimeDirectory(),
                "System.IO.Compression.FileSystem.dll");
            if (File.Exists(assemblyPath))
            {
                Assembly assembly = Assembly.LoadFrom(assemblyPath);
                zipFileType = assembly.GetType("System.IO.Compression.ZipFile", false);
            }

            if (zipFileType == null)
                throw new InvalidOperationException("Could not load .NET ZIP support.");
            return zipFileType;
        }

        private string GetInstalledVersion()
        {
            s7o_HUD_MENU menu = FindHudMenu();
            if (menu == null)
                throw new InvalidOperationException("The s7o HUD Menu is not available.");
            return menu.S7oInstalledVersion;
        }

        private void PersistInstalledVersion()
        {
            if (GetState() != UpdateState.PersistingVersion)
                return;

            var install = Interlocked.Exchange(ref _pendingInstall, null);
            if (install == null)
                return;

            try
            {
                s7o_HUD_MENU menu = FindHudMenu();
                if (menu == null || !menu.TrySetS7oInstalledVersion(install.Version))
                    throw new IOException("Could not save S7O_VERSION to s7o_HUD_MENU.ini.");
            }
            catch (Exception ex)
            {
                if (!ThreadPool.QueueUserWorkItem(_ => FailInstall(install, ex)))
                    FailInstall(install, ex);
                return;
            }

            if (!ThreadPool.QueueUserWorkItem(_ => install.Cleanup()))
                install.Cleanup();
            _statusMessage = TF("updates.status.updated", "Updated to v{0}. Restart TurboHUD to load the new files.", install.Version);
            Interlocked.Exchange(ref _state, (int)UpdateState.Updated);
        }

        private void FailInstall(InstallTransaction install, Exception cause)
        {
            string recovery = install?.Rollback();
            string reason = recovery == null ? cause.Message : cause.Message + " " + recovery;
            _statusMessage = TF("updates.status.install_failed", "Update installation failed: {0}", reason);
            Interlocked.Exchange(ref _state, (int)UpdateState.Failed);
        }

        private s7o_HUD_MENU FindHudMenu()
        {
            if (Hud == null || Hud.AllPlugins == null)
                return null;

            foreach (var plugin in Hud.AllPlugins)
            {
                s7o_HUD_MENU menu = plugin as s7o_HUD_MENU;
                if (menu != null)
                    return menu;
            }

            return null;
        }

        private UpdateState GetState()
        {
            return (UpdateState)Interlocked.CompareExchange(ref _state, 0, 0);
        }

        private static string T(string key, string fallback)
        {
            return s7o_Localization.Get(key, fallback);
        }

        private static string TF(string key, string fallback, params object[] args)
        {
            return s7o_Localization.Format(key, fallback, args);
        }

        private static string ComputeSha256(string path)
        {
            using (var sha256 = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                byte[] hash = sha256.ComputeHash(stream);
                return BitConverter.ToString(hash).Replace("-", string.Empty);
            }
        }

        private sealed class TimeoutWebClient : WebClient
        {
            protected override WebRequest GetWebRequest(Uri address)
            {
                WebRequest request = base.GetWebRequest(address);
                request.Timeout = 60000;
                HttpWebRequest httpRequest = request as HttpWebRequest;
                if (httpRequest != null)
                    httpRequest.ReadWriteTimeout = 60000;
                return request;
            }
        }
    }
}

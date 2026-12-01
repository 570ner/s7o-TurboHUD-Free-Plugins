using System;
using System.Collections;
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
        private volatile string _pendingInstalledVersion;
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
            try
            {
                archivePath = Path.Combine(Path.GetTempPath(), "s7o_plugins_" + Guid.NewGuid().ToString("N") + ".zip");
                using (var client = new TimeoutWebClient())
                    client.DownloadFile(new Uri(_downloadUrl), archivePath);

                if (!string.IsNullOrEmpty(_expectedSha256) &&
                    !string.Equals(ComputeSha256(archivePath), _expectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The downloaded archive failed its SHA-256 check.");

                int updatedFiles = ExtractS7oFiles(archivePath);
                if (updatedFiles == 0)
                    throw new InvalidDataException("The release archive contains no files under plugins/s7o.");

                _pendingInstalledVersion = _availableVersion;
                _statusMessage = TF(
                    "updates.status.saving_version",
                    "Release v{0} installed; existing INI files were preserved. Saving version...",
                    _availableVersion);
                Interlocked.Exchange(ref _state, (int)UpdateState.PersistingVersion);
            }
            catch (Exception ex)
            {
                _statusMessage = TF("updates.status.install_failed", "Update installation failed: {0}", ex.Message);
                Interlocked.Exchange(ref _state, (int)UpdateState.Failed);
            }
            finally
            {
                if (archivePath != null && File.Exists(archivePath))
                {
                    try
                    {
                        File.Delete(archivePath);
                    }
                    catch (IOException ex)
                    {
                        _statusMessage += " " + TF("updates.status.cleanup_failed", "Temporary archive cleanup failed: {0}", ex.Message);
                    }
                }
            }
        }

        private static int ExtractS7oFiles(string archivePath)
        {
            Type zipFileType = GetZipFileType();
            MethodInfo openRead = zipFileType.GetMethod("OpenRead", new[] { typeof(string) });
            if (openRead == null)
                throw new InvalidOperationException("The .NET runtime does not provide ZIP archive reading.");

            string pluginDirectory = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", "s7o"));
            string stagingDirectory = Path.Combine(Path.GetTempPath(), "s7o_update_stage_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDirectory);
            try
            {
                int stagedFiles = 0;
                object archive = openRead.Invoke(null, new object[] { archivePath });
                if (archive == null)
                    throw new InvalidDataException("Could not open the downloaded release archive.");

                try
                {
                    PropertyInfo entriesProperty = archive.GetType().GetProperty("Entries");
                    IEnumerable entries = entriesProperty == null
                        ? null
                        : entriesProperty.GetValue(archive, null) as IEnumerable;
                    if (entries == null)
                        throw new InvalidDataException("The release archive has no readable file list.");

                    string stagingPrefix = Path.GetFullPath(stagingDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    foreach (object entry in entries)
                    {
                        PropertyInfo nameProperty = entry.GetType().GetProperty("FullName");
                        string entryName = nameProperty == null ? null : nameProperty.GetValue(entry, null) as string;
                        if (string.IsNullOrEmpty(entryName))
                            continue;

                        string normalizedName = entryName.Replace('\\', '/');
                        if (!normalizedName.StartsWith(ArchivePrefix, StringComparison.OrdinalIgnoreCase))
                            continue;

                        string relativePath = normalizedName.Substring(ArchivePrefix.Length);
                        if (relativePath.Length == 0 || relativePath.EndsWith("/", StringComparison.Ordinal))
                            continue;

                        string[] segments = relativePath.Split('/');
                        bool invalidPath = false;
                        foreach (string segment in segments)
                        {
                            if (segment.Length == 0 || segment == "." || segment == ".." ||
                                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                            {
                                invalidPath = true;
                                break;
                            }
                        }
                        if (invalidPath)
                            throw new InvalidDataException("The archive contains an invalid destination path.");

                        string destination = Path.GetFullPath(Path.Combine(
                            stagingDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar)));
                        if (!destination.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The archive attempted to write outside its staging directory.");

                        MethodInfo openEntry = entry.GetType().GetMethod("Open", Type.EmptyTypes);
                        if (openEntry == null)
                            throw new InvalidDataException("Could not read an entry from the release archive.");

                        using (var source = openEntry.Invoke(entry, null) as Stream)
                        {
                            if (source == null)
                                throw new InvalidDataException("A release archive entry could not be opened.");

                            string directory = Path.GetDirectoryName(destination);
                            if (!Directory.Exists(directory))
                                Directory.CreateDirectory(directory);

                            using (var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                                source.CopyTo(target);
                        }
                        stagedFiles++;
                    }
                }
                finally
                {
                    IDisposable disposable = archive as IDisposable;
                    if (disposable != null)
                        disposable.Dispose();
                }

                if (stagedFiles == 0)
                    throw new InvalidDataException("The release archive contains no files under plugins/s7o.");

                if (Directory.Exists(pluginDirectory) &&
                    (File.GetAttributes(pluginDirectory) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The plugins/s7o directory is a reparse point; refusing to replace its contents.");

                RemoveExistingFilesExceptIni(pluginDirectory);
                int installedFiles = CopyStagedFiles(stagingDirectory, pluginDirectory);
                if (installedFiles == 0)
                    throw new InvalidDataException("The release archive did not install any files.");

                return installedFiles;
            }
            finally
            {
                if (Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, true);
            }
        }

        private static void RemoveExistingFilesExceptIni(string directory)
        {
            if (!Directory.Exists(directory))
                return;

            foreach (string file in Directory.GetFiles(directory))
            {
                if (!string.Equals(Path.GetExtension(file), ".ini", StringComparison.OrdinalIgnoreCase))
                    File.Delete(file);
            }

            foreach (string childDirectory in Directory.GetDirectories(directory))
            {
                if ((File.GetAttributes(childDirectory) & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(childDirectory, false);
                    continue;
                }

                RemoveExistingFilesExceptIni(childDirectory);
                if (Directory.GetFileSystemEntries(childDirectory).Length == 0)
                    Directory.Delete(childDirectory, false);
            }
        }

        private static int CopyStagedFiles(string sourceDirectory, string destinationDirectory)
        {
            Directory.CreateDirectory(destinationDirectory);
            int copiedFiles = 0;

            foreach (string sourceFile in Directory.GetFiles(sourceDirectory))
            {
                string destinationFile = Path.Combine(destinationDirectory, Path.GetFileName(sourceFile));
                if (string.Equals(Path.GetExtension(sourceFile), ".ini", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(destinationFile))
                    continue;

                File.Copy(sourceFile, destinationFile, true);
                copiedFiles++;
            }

            foreach (string sourceSubdirectory in Directory.GetDirectories(sourceDirectory))
            {
                string destinationSubdirectory = Path.Combine(
                    destinationDirectory, Path.GetFileName(sourceSubdirectory));
                copiedFiles += CopyStagedFiles(sourceSubdirectory, destinationSubdirectory);
            }

            return copiedFiles;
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

            string version = Interlocked.Exchange(ref _pendingInstalledVersion, null);
            if (string.IsNullOrEmpty(version))
                return;

            try
            {
                s7o_HUD_MENU menu = FindHudMenu();
                if (menu == null || !menu.TrySetS7oInstalledVersion(version))
                    throw new IOException("Could not save S7O_VERSION to s7o_HUD_MENU.ini.");

                _statusMessage = TF("updates.status.updated", "Updated to v{0}. Restart TurboHUD to load the new files.", version);
                Interlocked.Exchange(ref _state, (int)UpdateState.Updated);
            }
            catch (Exception ex)
            {
                _statusMessage = TF("updates.status.save_failed", "Files were installed, but S7O_VERSION could not be saved: {0}", ex.Message);
                Interlocked.Exchange(ref _state, (int)UpdateState.Failed);
            }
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

using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace PCLCS.Ai;

public sealed class AiContent(Func<string, JToken> metadata,
    Func<string, JObject, AiTurn, CancellationToken, JToken> native,
    Func<string, string, bool> confirm)
{
    private sealed record Project(string Source, string Id, string Slug, string Title, string Kind, string Url)
    {
        internal string Key => Source + ":" + Id;
        internal JObject Describe(bool exact) => new()
        {
            ["id"] = Key, ["title"] = Title, ["url"] = Url, ["kind"] = Kind, ["exact"] = exact
        };
    }
    private sealed record Release(Project Project, string Id, string Name, string Url, string Hash,
        string Algorithm, IReadOnlyList<(string Project, string Version)> Dependencies, bool Stable);

    private static readonly HttpClient Downloads = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(3)
    };
    private const string Modrinth = "https://api.modrinth.com/v2";
    private const string CurseForge = "https://api.curseforge.com/v1";
    private const long MaxFileSize = 2L * 1024 * 1024 * 1024;
    private readonly Dictionary<string, (Project Project, bool Exact)> _found = new(StringComparer.OrdinalIgnoreCase);

    internal void Clear() => _found.Clear();
    private static JObject Result(string message, bool changed = false) => new()
    {
        ["message"] = message, ["changed"] = changed
    };
    private static string S(JToken? token, string property) => token?[property]?.ToString() ?? "";
    private static DateTimeOffset PublishedAt(JToken item, string property) => (item[property] as JValue)?.Value switch
    {
        DateTimeOffset timestamp => timestamp,
        DateTime timestamp => new DateTimeOffset(timestamp),
        string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) => timestamp,
        _ => DateTimeOffset.MinValue
    };
    private static IEnumerable<JToken> List(JToken? token) => (token as JArray)?.AsEnumerable() ?? Enumerable.Empty<JToken>();
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string Key(string value) => Regex.Replace(value.ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
    private static bool IsId(string value) => Regex.IsMatch(value, @"^[a-zA-Z0-9_.+-]{1,150}$");
    private static int ClassId(string kind) => kind switch
    {
        "mod" => 6, "shader" => 6552, "resourcepack" => 12, "modpack" => 4471,
        _ => throw new InvalidOperationException("Unsupported project type.")
    };
    private static string Category(string kind) => kind switch
    {
        "mod" => "mc-mods", "shader" => "shaders", "resourcepack" => "texture-packs", "modpack" => "modpacks",
        _ => throw new InvalidOperationException("Unsupported project type.")
    };
    private static AiTarget Target(AiTurn turn) => turn.Target ?? throw new InvalidOperationException("请先选择实例 / Select an instance first.");
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static void Changes(AiTurn turn)
    {
        if (!turn.Preferences.AllowChanges) throw new InvalidOperationException("AI 修改权限已关闭 / AI changes are disabled.");
    }

    internal JToken Execute(string tool, JObject args, AiTurn turn, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return tool switch
        {
            "search_content" => Search(S(args, "query"), S(args, "kind"), token),
            "install_content" => Install(S(args, "project"), turn, token),
            "get_instance" => GetInstance(turn),
            "diagnose" => Diagnose(turn),
            "repair_dependencies" => RepairDependencies(turn, token),
            "manage_content" when S(args, "kind") != "instance" => Manage(args, turn, token),
            _ => native(tool, args, turn, token)
        };
    }

    private static Project? ParseProject(JToken item, string source, string kind)
    {
        var slug = S(item, "slug");
        if (!IsId(slug)) return null;
        if (source == "modrinth")
        {
            if (S(item, "project_type") != kind) return null;
            var id = S(item, "project_id");
            if (id.Length == 0) id = S(item, "id");
            return IsId(id) ? new Project(source, id, slug, S(item, "title"), kind,
                "https://modrinth.com/" + kind + "/" + slug) : null;
        }
        if (S(item, "classId") != ClassId(kind).ToString()) return null;
        var cfId = S(item, "id");
        return int.TryParse(cfId, out _) ? new Project(source, cfId, slug, S(item, "name"), kind,
            "https://www.curseforge.com/minecraft/" + Category(kind) + "/" + slug) : null;
    }

    private JObject Search(string query, string kind, CancellationToken token)
    {
        query = query.Trim();
        _ = ClassId(kind);
        if (query.Length is 0 or > 250) throw new InvalidOperationException("Enter a project name or an official project URL.");
        var sources = new[] { "modrinth", "curseforge" };
        var projectQuery = query;
        bool url = Uri.TryCreate(query, UriKind.Absolute, out var link) && query.Contains("://");
        if (url)
        {
            if (link!.Scheme != "https" || link.UserInfo.Length != 0) throw new InvalidOperationException("Unsupported project link.");
            var parts = link.AbsolutePath.Trim('/').Split('/');
            if ((link.Host is "modrinth.com" or "www.modrinth.com") && parts.Length >= 2 &&
                (parts[0] == "project" || parts[0] == kind))
            {
                sources = new[] { "modrinth" };
                projectQuery = parts[1];
            }
            else if ((link.Host is "curseforge.com" or "www.curseforge.com") && parts.Length >= 3 &&
                     parts[0] == "minecraft" && parts[1] == Category(kind))
            {
                sources = new[] { "curseforge" };
                projectQuery = parts[2];
            }
            else throw new InvalidOperationException("Project link does not match its type.");
            if (!IsId(projectQuery)) throw new InvalidOperationException("Invalid project slug.");
        }

        var projects = new List<Project>();
        var errors = new JArray();
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (source == "modrinth")
                {
                    if (IsId(projectQuery))
                    {
                        try
                        {
                            var direct = ParseProject(metadata(Modrinth + "/project/" + Escape(projectQuery)), source, kind);
                            if (direct != null) { projects.Add(direct); continue; }
                        }
                        catch (Exception) when (!token.IsCancellationRequested) { }
                    }
                    var facets = new JArray(new JArray("project_type:" + kind)).ToString(Formatting.None);
                    var response = metadata(Modrinth + "/search?limit=10&query=" + Escape(projectQuery) + "&facets=" + Escape(facets));
                    projects.AddRange(List(response["hits"]).Select(item => ParseProject(item, source, kind)).OfType<Project>());
                }
                else
                {
                    var root = CurseForge + "/mods";
                    if (int.TryParse(projectQuery, out _))
                    {
                        var direct = ParseProject(metadata(root + "/" + projectQuery)["data"] ?? new JObject(), source, kind);
                        if (direct != null) projects.Add(direct);
                        continue;
                    }
                    var parameters = "?gameId=432&classId=" + ClassId(kind) + "&pageSize=15";
                    var slug = Regex.Replace(projectQuery.ToLowerInvariant().Replace("'", ""), "[^a-z0-9_-]+", "-").Trim('-');
                    if (IsId(slug))
                    {
                        var bySlug = metadata(root + "/search" + parameters + "&slug=" + Escape(slug));
                        projects.AddRange(List(bySlug["data"]).Select(item => ParseProject(item, source, kind)).OfType<Project>()
                            .Where(p => Same(p.Slug, slug)));
                    }
                    if (!url && !projects.Any(p => p.Source == source && (Same(p.Slug, slug) || Key(p.Title) == Key(projectQuery))))
                    {
                        var response = metadata(root + "/search" + parameters + "&searchFilter=" + Escape(projectQuery));
                        projects.AddRange(List(response["data"]).Select(item => ParseProject(item, source, kind)).OfType<Project>());
                    }
                }
            }
            catch (Exception) when (!token.IsCancellationRequested) { errors.Add(source); }
        }
        token.ThrowIfCancellationRequested();
        bool Matches(Project p) => Same(p.Id, projectQuery) || Same(p.Slug, projectQuery) || (!url && Key(p.Title) == Key(projectQuery));
        var distinct = projects.GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        var exactCount = distinct.Count(Matches);
        var results = new JArray();
        foreach (var project in distinct.OrderByDescending(Matches).Take(12))
        {
            var exact = exactCount == 1 && Matches(project);
            _found[project.Key] = (project, exact);
            results.Add(project.Describe(exact));
        }
        return new JObject { ["projects"] = results, ["unavailable_sources"] = errors };
    }

    private JToken Install(string projectKey, AiTurn turn, CancellationToken token)
    {
        Changes(turn);
        if (!_found.TryGetValue(projectKey, out var found)) throw new InvalidOperationException("Search for the project first.");
        var target = found.Project.Kind == "modpack" ? turn.Target : Target(turn);
        var explicitlyRequested = turn.Request.IndexOf(found.Project.Url, StringComparison.OrdinalIgnoreCase) >= 0 ||
            Key(found.Project.Title).Length >= 3 && Key(turn.Request).Contains(Key(found.Project.Title)) ||
            Key(found.Project.Slug).Length >= 3 && Key(turn.Request).Contains(Key(found.Project.Slug));
        if ((!found.Exact || !explicitlyRequested) &&
            !confirm("Install / 安装", found.Project.Title + "\n" + found.Project.Url + "\n" +
                (target?.Name ?? "New instance / 新实例")))
        {
            var cancelled = Result(turn.Preferences.English
                ? "Installation cancelled at the project confirmation."
                : "本次安装在项目确认时取消。");
            cancelled["status"] = "cancelled";
            return cancelled;
        }
        native("check_write", new JObject { ["new_instance"] = found.Project.Kind == "modpack" }, turn, token);
        if (found.Project.Kind == "modpack")
        {
            var release = Pick(found.Project, null, "", turn.Preferences.AllowPrerelease);
            var staging = StageDirectory();
            try
            {
                var packagePath = Path.Combine(staging, release.Name);
                Download(release, packagePath, token);
                ValidatePack(packagePath, release.Project.Source);
                return native("install_modpack", new JObject
                {
                    ["path"] = packagePath,
                    ["name"] = SafeInstanceName(found.Project.Slug)
                }, turn, token);
            }
            finally { CleanStage(staging); }
        }
        var selected = Pick(found.Project, target, "", turn.Preferences.AllowPrerelease);
        if (selected.Project.Kind != "shader") return InstallReleases(new[] { selected }, target!, turn, token);
        var installed = new HashSet<string>(LocalMods(target!).Select(mod => mod.Id), StringComparer.OrdinalIgnoreCase);
        if (installed.Contains("iris") || installed.Contains("oculus"))
            return InstallReleases(new[] { selected }, target!, turn, token);
        Release? shaderLoader = null;
        try
        {
            var slug = target!.Loader == "forge" ? "oculus" : "iris";
            if (target.Loader is "fabric" or "forge" or "neoforge")
            {
                var loaderProject = Dependency("modrinth", slug, "");
                shaderLoader = Pick(loaderProject, target, "", turn.Preferences.AllowPrerelease);
            }
        }
        catch (Exception) when (!token.IsCancellationRequested) { }
        if (shaderLoader != null && confirm("Shader support / 光影加载支持", target!.Name + "\n" +
            shaderLoader.Project.Title + "\n" + shaderLoader.Project.Url))
            return InstallReleases(new[] { selected, shaderLoader }, target!, turn, token);
        var shaderOnly = (JObject)InstallReleases(new[] { selected }, target!, turn, token);
        shaderOnly["note"] = "The shader pack needs compatible Iris, Oculus, or OptiFine support to run.";
        return shaderOnly;
    }

    private Release Pick(Project project, AiTarget? target, string versionId, bool allowPrerelease)
    {
        var isMod = project.Kind == "mod";
        if (isMod && target?.Loader is not ("fabric" or "forge" or "neoforge" or "quilt"))
            throw new InvalidOperationException("Choose an instance with a compatible mod loader.");
        var requiredVersion = target?.GameVersion ?? "";
        IEnumerable<Release> releases;
        if (project.Source == "modrinth")
        {
            var path = Modrinth + "/project/" + Escape(project.Id) + "/version";
            var filters = new List<string>();
            if (requiredVersion.Length != 0)
                filters.Add("game_versions=" + Escape(new JArray(requiredVersion).ToString(Formatting.None)));
            if (isMod) filters.Add("loaders=" + Escape(new JArray(target!.Loader).ToString(Formatting.None)));
            var raw = versionId.Length == 0
                ? List(metadata(path + (filters.Count == 0 ? "" : "?" + string.Join("&", filters))))
                : new[] { metadata(Modrinth + "/version/" + Escape(versionId)) };
            releases = raw.Where(v => S(v, "project_id") == project.Id &&
                (requiredVersion.Length == 0 || List(v["game_versions"]).Any(x => Same(x.ToString(), requiredVersion))) &&
                (!isMod || List(v["loaders"]).Any(x => Same(x.ToString(), target!.Loader))))
                .OrderByDescending(v => PublishedAt(v, "date_published"))
                .Select(v =>
                {
                    var files = List(v["files"]).Where(f => FileType(S(f, "filename"), project.Kind));
                    var file = files.FirstOrDefault(f => S(f, "primary") == "True") ?? files.FirstOrDefault();
                    return new Release(project, S(v, "id"), S(file, "filename"), S(file, "url"),
                        S(file?["hashes"], "sha512"), "sha512",
                        List(v["dependencies"]).Where(d => S(d, "dependency_type") == "required")
                            .Select(d => (S(d, "project_id"), S(d, "version_id"))).ToArray(),
                        S(v, "version_type") == "release");
                });
        }
        else
        {
            var root = CurseForge + "/mods/" + Escape(project.Id) + "/files";
            var filter = requiredVersion.Length == 0 ? "" : "&gameVersion=" + Escape(requiredVersion);
            var loader = target?.Loader switch { "forge" => 1, "fabric" => 4, "quilt" => 5, "neoforge" => 6, _ => 0 };
            if (isMod) filter += "&modLoaderType=" + loader;
            var raw = versionId.Length == 0
                ? List(metadata(root + "?pageSize=50" + filter)["data"])
                : new[] { metadata(root + "/" + Escape(versionId))["data"] ?? new JObject() };
            releases = raw.Where(v => S(v, "modId") == project.Id &&
                (requiredVersion.Length == 0 || List(v["gameVersions"]).Any(x => Same(x.ToString(), requiredVersion))) &&
                (!isMod || List(v["gameVersions"]).Any(x => Same(x.ToString(), target!.Loader))))
                .OrderByDescending(v => PublishedAt(v, "fileDate"))
                .Select(v => new Release(project, S(v, "id"), S(v, "fileName"), S(v, "downloadUrl"),
                    S(List(v["hashes"]).FirstOrDefault(x => S(x, "algo") == "1"), "value"), "sha1",
                    List(v["dependencies"]).Where(d => S(d, "relationType") == "3")
                        .Select(d => (S(d, "modId"), "")).ToArray(), S(v, "releaseType") == "1"));
        }
        var candidates = releases.Where(r => FileType(r.Name, project.Kind)).ToList();
        var release = candidates.FirstOrDefault(r => r.Stable) ?? (allowPrerelease ? candidates.FirstOrDefault() : null);
        if (release == null)
            throw new InvalidOperationException(candidates.Count > 0
                ? project.Title + " 只有兼容的测试版。可在 API 设置中允许测试版 / Only a compatible prerelease is available."
                : project.Title + " 没有匹配版本 / No compatible file was found.");
        if (!Uri.TryCreate(release.Url, UriKind.Absolute, out var uri) || !TrustedDownload(uri, project.Source) ||
            !Regex.IsMatch(release.Hash, release.Algorithm == "sha512" ? "^[a-fA-F0-9]{128}$" : "^[a-fA-F0-9]{40}$"))
            throw new InvalidOperationException(project.Title + " 缺少可验证的官方下载 / No verifiable official download is available.");
        return release;
    }

    private static bool TrustedDownload(Uri uri, string source) =>
        uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.IsDefaultPort && (source == "modrinth"
            ? uri.Host == "cdn.modrinth.com"
            : uri.Host == "forgecdn.net" || uri.Host.EndsWith(".forgecdn.net", StringComparison.Ordinal));

    private static bool FileType(string filename, string kind)
    {
        if (!SafeName(filename)) return false;
        var extension = Path.GetExtension(filename);
        return kind switch
        {
            "mod" => Same(extension, ".jar"),
            "modpack" => Same(extension, ".zip") || Same(extension, ".mrpack"),
            _ => Same(extension, ".zip")
        };
    }

    public static bool SafeName(string name) => name.Length is > 0 and < 240 && name == name.Trim().TrimEnd('.') &&
        name != "." && name != ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase);

    private static string SafeInstanceName(string name) => SafeName(name) ? name : "AI-" + Guid.NewGuid().ToString("N").Substring(0, 8);

    private Project Dependency(string source, string projectId, string versionId)
    {
        if (projectId.Length == 0 && source == "modrinth" && IsId(versionId))
            projectId = S(metadata(Modrinth + "/version/" + Escape(versionId)), "project_id");
        if (!IsId(projectId)) throw new InvalidOperationException("A required dependency does not identify its project.");
        var item = source == "modrinth"
            ? metadata(Modrinth + "/project/" + Escape(projectId))
            : metadata(CurseForge + "/mods/" + Escape(projectId))["data"] ?? new JObject();
        return ParseProject(item, source, "mod") ?? throw new InvalidOperationException("Invalid dependency project.");
    }

    private JToken InstallReleases(IEnumerable<Release> selected, AiTarget target, AiTurn turn, CancellationToken token,
        IReadOnlyDictionary<string, string>? requiredIds = null)
    {
        var plan = new Dictionary<string, Release>(StringComparer.OrdinalIgnoreCase);
        void Resolve(Release release)
        {
            token.ThrowIfCancellationRequested();
            if (plan.TryGetValue(release.Project.Key, out var existing))
            {
                if (existing.Id != release.Id) throw new InvalidOperationException("Conflicting dependency versions.");
                return;
            }
            if (plan.Count == 30) throw new InvalidOperationException("Too many required dependencies in one installation.");
            plan.Add(release.Project.Key, release);
            foreach (var dependency in release.Dependencies)
            {
                var project = Dependency(release.Project.Source, dependency.Project, dependency.Version);
                Resolve(Pick(project, target, dependency.Version, turn.Preferences.AllowPrerelease));
            }
        }
        foreach (var release in selected) Resolve(release);
        var stage = StageDirectory();
        var placed = new List<string>();
        try
        {
            var pending = new List<(string Temporary, string Destination, Release Release)>();
            var installedIds = LocalMods(target).GroupBy(mod => mod.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            foreach (var release in plan.Values)
            {
                token.ThrowIfCancellationRequested();
                var folder = SafeFolder(target, release.Project.Kind);
                var destination = Path.Combine(folder, release.Name);
                if (File.Exists(destination))
                {
                    CheckPath(destination);
                    if (Verify(destination, release)) continue;
                    throw new IOException("Existing file differs: " + release.Name);
                }
                if (File.Exists(destination + ".disabled")) throw new IOException("File is disabled: " + release.Name);
                if (pending.Any(p => Same(p.Destination, destination))) throw new IOException("Conflicting filenames: " + release.Name);
                var temporary = Path.Combine(stage, Guid.NewGuid().ToString("N") + Path.GetExtension(release.Name));
                Download(release, temporary, token);
                if (release.Project.Kind == "mod")
                {
                    var manifest = ReadMod(temporary);
                    if (requiredIds != null && requiredIds.TryGetValue(release.Project.Key, out var id) &&
                        !manifest.Any(mod => Same(mod.Id, id)))
                        throw new InvalidDataException("The selected file does not provide required mod ID " + id + ".");
                    foreach (var mod in manifest)
                    {
                        if (installedIds.TryGetValue(mod.Id, out var copies))
                        {
                            if (mod.Version.Length > 0 && !mod.Version.Contains("${") &&
                                copies.Any(copy => copy.Version == mod.Version))
                            {
                                File.Delete(temporary);
                                break;
                            }
                            throw new IOException("An active version of " + mod.Id + " already exists. Disable it before replacing it.");
                        }
                    }
                    if (!File.Exists(temporary)) continue;
                    foreach (var mod in manifest) installedIds[mod.Id] = new List<LocalMod> { mod };
                }
                pending.Add((temporary, destination, release));
            }
            native("check_write", new JObject(), turn, token);
            foreach (var item in pending)
            {
                token.ThrowIfCancellationRequested();
                CheckPath(Path.GetDirectoryName(item.Destination)!);
                Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
                var side = item.Destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.Copy(item.Temporary, side);
                    File.Move(side, item.Destination);
                    placed.Add(item.Destination);
                }
                finally { if (File.Exists(side)) File.Delete(side); }
            }
            return new JObject
            {
                ["changed"] = placed.Count != 0, ["instance"] = target.Name,
                ["installed"] = new JArray(placed.Select(Path.GetFileName)),
                ["message"] = placed.Count == 0 ? "Compatible files are already installed." : "Installation completed."
            };
        }
        catch
        {
            foreach (var path in placed) if (File.Exists(path)) File.Delete(path);
            throw;
        }
        finally { CleanStage(stage); }
    }

    private static void Download(Release release, string path, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            DownloadFile(release, path, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("文件下载超时 / The file download timed out.");
        }
        if (!Verify(path, release)) throw new IOException("Downloaded file hash did not match: " + release.Name);
        using var zip = ZipFile.OpenRead(path);
        if (zip.Entries.Count == 0) throw new InvalidDataException("Downloaded archive is empty.");
    }

    private static HttpResponseMessage OpenDownload(Release release, CancellationToken token)
    {
        const int maxRedirects = 5;
        var address = new Uri(release.Url, UriKind.Absolute);
        var visited = new HashSet<Uri>();
        for (int redirects = 0; ; redirects++)
        {
            if (!TrustedDownload(address, release.Project.Source))
                throw new IOException("下载地址不在项目平台的 HTTPS CDN 范围内 / Download URL is outside the platform's HTTPS CDN.");
            if (!visited.Add(address))
                throw new IOException("文件下载发生循环跳转 / The download redirected in a loop.");
            var response = Downloads.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).GetAwaiter().GetResult();
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var status = (int)response.StatusCode;
                if (status is not (301 or 302 or 303 or 307 or 308))
                    throw new IOException($"文件下载失败（HTTP {status}，{address.Host}） / File download failed.");
                if (redirects == maxRedirects)
                    throw new IOException("文件下载跳转次数过多 / Too many download redirects.");
                var location = response.Headers.Location;
                if (location == null || !Uri.TryCreate(address, location, out var next))
                    throw new IOException("文件下载跳转缺少有效地址 / The download redirect has no valid destination.");
                address = next;
            }
        }
    }

    private static void DownloadFile(Release release, string path, CancellationToken token)
    {
        using var response = OpenDownload(release, token);
        if (response.Content.Headers.ContentLength > MaxFileSize) throw new IOException("Download is too large.");
        using (var input = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[65536];
            int count;
            while ((count = input.ReadAsync(buffer, 0, buffer.Length, token).GetAwaiter().GetResult()) != 0)
            {
                if (output.Position + count > MaxFileSize) throw new IOException("Download is too large.");
                output.Write(buffer, 0, count);
            }
        }
    }

    private static bool Verify(string path, Release release)
    {
        using HashAlgorithm hash = release.Algorithm == "sha512" ? SHA512.Create() : SHA1.Create();
        using var file = File.OpenRead(path);
        return Same(BitConverter.ToString(hash.ComputeHash(file)).Replace("-", ""), release.Hash);
    }

    private static void ValidatePack(string path, string source)
    {
        using var zip = ZipFile.OpenRead(path);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long length = 0;
        if (zip.Entries.Count > 30000) throw new InvalidDataException("The modpack contains too many files.");
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/').TrimEnd('/');
            if (!PackPath(name) || !names.Add(name) || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException("The modpack contains an unsafe path.");
            length = checked(length + entry.Length);
            if (length > 12L * 1024 * 1024 * 1024) throw new InvalidDataException("The modpack expands beyond the size limit.");
        }
        var index = zip.GetEntry(source == "modrinth" ? "modrinth.index.json" : "manifest.json");
        if (index == null || index.Length > 8 * 1024 * 1024) throw new InvalidDataException("Missing or oversized modpack manifest.");
        using var reader = new StreamReader(index.Open());
        var manifest = JObject.Parse(reader.ReadToEnd());
        if (source == "modrinth")
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in List(manifest["files"]))
            {
                var filename = S(file, "path");
                if (!PackPath(filename) || !paths.Add(filename))
                    throw new InvalidDataException("Invalid modpack file path.");
                foreach (var download in List(file["downloads"]))
                {
                    if (!Uri.TryCreate(download.ToString(), UriKind.Absolute, out var uri) || !TrustedDownload(uri, "modrinth"))
                        throw new InvalidDataException("The modpack references a file outside Modrinth's CDN.");
                }
            }
        }
        else if (!PackPath(S(manifest, "overrides")))
            throw new InvalidDataException("Invalid CurseForge override path.");
    }

    private static bool PackPath(string path) => path.Length > 0 && path.Length < 500 &&
        path.Replace('\\', '/').Split('/').All(SafeName);

    private static string StageDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "PCL-AI-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanStage(string path)
    {
        foreach (var file in Directory.GetFiles(path)) File.Delete(file);
        Directory.Delete(path);
    }

    public static void CheckPath(string path)
    {
        for (var part = Path.GetFullPath(path); part != null; part = Path.GetDirectoryName(part))
            if ((Directory.Exists(part) || File.Exists(part)) &&
                (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked paths are not supported for AI file operations.");
    }

    private static string SafeFolder(AiTarget target, string kind)
    {
        var child = kind switch
        {
            "mod" => "mods", "shader" => "shaderpacks", "resourcepack" => "resourcepacks",
            _ => throw new InvalidOperationException("Unsupported content type.")
        };
        var folder = Path.Combine(target.GamePath, child);
        CheckPath(folder);
        return folder;
    }

    private static IEnumerable<string> Files(AiTarget target, string kind)
    {
        var folder = SafeFolder(target, kind);
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Where(path =>
            FileType(ActiveName(Path.GetFileName(path)), kind)) : Enumerable.Empty<string>();
    }

    private static string ActiveName(string filename) => filename.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
        ? filename.Substring(0, filename.Length - ".disabled".Length) : filename;

    private JToken GetInstance(AiTurn turn)
    {
        var target = Target(turn);
        var result = target.Describe();
        foreach (var kind in new[] { "mod", "shader", "resourcepack" })
            result[kind + "_files"] = new JArray(Files(target, kind).Take(180).Select(Path.GetFileName));
        result["settings"] = native("read_settings", new JObject(), turn, CancellationToken.None);
        return result;
    }

    private JToken Manage(JObject args, AiTurn turn, CancellationToken token)
    {
        Changes(turn);
        if (!turn.Preferences.AllowRemoval)
            throw new InvalidOperationException("请先在 API 设置中允许删除或禁用 / Enable removal and disabling in API settings.");
        var target = Target(turn);
        var kind = S(args, "kind");
        var name = S(args, "name");
        var action = S(args, "action");
        if (!SafeName(name) || action is not ("disable" or "enable" or "remove")) throw new InvalidOperationException("Invalid operation.");
        var matches = Files(target, kind).Where(f => Same(Path.GetFileName(f), name)).ToList();
        if (matches.Count == 0) matches = Files(target, kind).Where(f => Same(ActiveName(Path.GetFileName(f)), name)).ToList();
        if (matches.Count != 1) throw new InvalidOperationException("Specify one exact installed filename.");
        var path = matches[0];
        CheckPath(path);
        var active = Same(Path.GetFileName(path), ActiveName(Path.GetFileName(path)));
        if ((action == "disable" && !active) || (action == "enable" && active)) return Result("Already in the requested state.");
        if (!confirm(action + " / 确认操作", target.Name + "\n" + Path.GetFileName(path))) return Result("Operation declined in the launcher.");
        native("check_write", new JObject(), turn, token);
        var destination = action == "disable" ? path + ".disabled" :
            action == "enable" ? Path.Combine(Path.GetDirectoryName(path)!, ActiveName(Path.GetFileName(path))) :
            Path.Combine(target.GamePath, "PCL-AI-Recovery", Guid.NewGuid().ToString("N"), Path.GetFileName(path));
        CheckPath(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Move(path, destination);
        return Result(action == "remove" ? "Moved to PCL-AI-Recovery under the game directory." : action + " completed.", true);
    }

    private sealed record LocalMod(string Id, string Version, string[] Required);
    private static IEnumerable<LocalMod> LocalMods(AiTarget target) => Files(target, "mod")
        .Where(p => Same(Path.GetExtension(p), ".jar")).Take(400).SelectMany(ReadMod);

    private static IReadOnlyList<LocalMod> ReadMod(string path)
    {
        CheckPath(path);
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var fabric = zip.GetEntry("fabric.mod.json");
            if (fabric != null && fabric.Length <= 256 * 1024)
            {
                using var stream = new StreamReader(fabric.Open());
                var manifest = JObject.Parse(stream.ReadToEnd());
                return FabricMods(manifest);
            }
            var forge = zip.GetEntry("META-INF/neoforge.mods.toml") ?? zip.GetEntry("META-INF/mods.toml");
            if (forge == null || forge.Length > 256 * 1024) return Array.Empty<LocalMod>();
            using var reader = new StreamReader(forge.Open());
            var toml = reader.ReadToEnd();
            var mods = new List<LocalMod>();
            foreach (Match match in Regex.Matches(toml, @"(?ms)^\s*\[\[mods\]\]\s*(.*?)(?=^\s*\[|\z)"))
            {
                var id = TomlValue(match.Groups[1].Value, "modId");
                if (!IsId(id)) continue;
                var dependencies = Regex.Matches(toml, @"(?ms)^\s*\[\[dependencies\." + Regex.Escape(id) + @"\]\]\s*(.*?)(?=^\s*\[|\z)")
                    .Cast<Match>().Select(d => d.Groups[1].Value)
                    .Where(d => Same(TomlValue(d, "mandatory"), "true") || Same(TomlValue(d, "type"), "required"))
                    .Where(d => !Same(TomlValue(d, "side"), "server"))
                    .Select(d => TomlValue(d, "modId")).Where(IsId).ToArray();
                mods.Add(new LocalMod(id, TomlValue(match.Groups[1].Value, "version"), dependencies));
            }
            return mods;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { return Array.Empty<LocalMod>(); }
    }

    private static LocalMod[] FabricMods(JObject manifest)
    {
        var deps = (manifest["depends"] as JObject)?.Properties().Select(x => x.Name).ToArray() ?? Array.Empty<string>();
        var version = S(manifest, "version");
        return new[] { new LocalMod(S(manifest, "id"), version, deps) }
            .Concat(List(manifest["provides"]).Where(id => id.Type == JTokenType.String)
                .Select(id => new LocalMod(id.ToString(), version, Array.Empty<string>())))
            .Where(mod => IsId(mod.Id)).ToArray();
    }

    private static IEnumerable<LocalMod> NestedFabricMods(string path)
    {
        CheckPath(path);
        var mods = new List<LocalMod>();
        try
        {
            using var outer = ZipFile.OpenRead(path);
            var manifest = outer.GetEntry("fabric.mod.json");
            if (manifest == null || manifest.Length > 256 * 1024) return mods;
            using var root = new StreamReader(manifest.Open());
            foreach (var declared in List(JObject.Parse(root.ReadToEnd())["jars"]).Take(200))
            {
                var child = outer.GetEntry(S(declared, "file"));
                if (child == null || child.Length > 16 * 1024 * 1024) continue;
                using var data = new MemoryStream();
                using (var bytes = child.Open()) bytes.CopyTo(data);
                data.Position = 0;
                using var inner = new ZipArchive(data, ZipArchiveMode.Read);
                var entry = inner.GetEntry("fabric.mod.json");
                if (entry == null || entry.Length > 256 * 1024) continue;
                using var reader = new StreamReader(entry.Open());
                mods.AddRange(FabricMods(JObject.Parse(reader.ReadToEnd())));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { }
        return mods;
    }

    private static string TomlValue(string text, string key)
    {
        var match = Regex.Match(text, @"(?m)^\s*" + key + @"\s*=\s*[""']?([^""'\r\n#]+)");
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }

    private static string[] Missing(AiTarget target)
    {
        var mods = LocalMods(target).ToList();
        if (target.Loader == "fabric")
            mods.AddRange(Files(target, "mod").Where(path => Same(Path.GetExtension(path), ".jar"))
                .Take(400).SelectMany(NestedFabricMods));
        var present = new HashSet<string>(mods.Select(m => m.Id), StringComparer.OrdinalIgnoreCase)
            { "minecraft", "java", "fabricloader", "fabric-loader", "quilt_loader", "forge", "neoforge" };
        return mods.SelectMany(m => m.Required).Where(IsId).Where(id => !present.Contains(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
    }

    private static JObject Diagnose(AiTurn turn)
    {
        var target = Target(turn);
        var result = target.Describe();
        result["possible_missing_dependencies"] = new JArray(Missing(target));
        result["duplicate_top_level_mod_ids"] = new JArray(LocalMods(target).GroupBy(m => m.Id)
            .Where(g => g.Count() > 1).Select(g => g.Key));
        result["log_sharing"] = turn.Preferences.ShareLogs;
        if (!turn.Preferences.ShareLogs) return result;
        var reports = Path.Combine(target.GamePath, "crash-reports");
        CheckPath(reports);
        var latest = Directory.Exists(reports) ? Directory.EnumerateFiles(reports, "*.txt")
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null;
        var log = latest ?? Path.Combine(target.GamePath, "logs", "latest.log");
        CheckPath(log);
        if (!File.Exists(log)) return result;
        using var reader = new StreamReader(File.Open(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var buffer = new char[16000];
        var logText = new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
        logText = logText.Replace(target.GamePath, "<game-directory>").Replace(target.VersionPath, "<instance-directory>");
        result["log_excerpt"] = AiSession.Redact(logText);
        return result;
    }

    private JToken RepairDependencies(AiTurn turn, CancellationToken token)
    {
        Changes(turn);
        var target = Target(turn);
        var ids = Missing(target);
        if (ids.Length == 0) return Result("No missing required dependency was identified in local mod metadata.");
        var releases = new List<Release>();
        var required = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unresolved = new JArray();
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var search = Search(id, "mod", token);
            var exact = List(search["projects"]).Where(p => S(p, "exact") == "True").ToList();
            if (exact.Count != 1 || !_found.TryGetValue(S(exact[0], "id"), out var found))
            {
                unresolved.Add(id);
                continue;
            }
            releases.Add(Pick(found.Project, target, "", turn.Preferences.AllowPrerelease));
            required[found.Project.Key] = id;
        }
        if (releases.Count == 0) return new JObject { ["changed"] = false, ["unresolved"] = unresolved };
        if (!confirm("Repair dependencies / 补装前置", target.Name + "\n" +
            string.Join("\n", releases.Select(r => r.Project.Title + " " + r.Project.Url))))
            return Result("Repair declined in the launcher.");
        var result = (JObject)InstallReleases(releases, target, turn, token, required);
        result["unresolved"] = unresolved;
        return result;
    }
}

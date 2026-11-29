using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConexyAI.Hub;

// HUB_PROTOCOL: guards the single-source SignalR contract (protocol/hub-events.json).
//
// The manifest is the source of truth; scripts/generate-hub-protocol.mjs rewrites
// ConexyAI.Shared/Protocol/HubEvents.cs and frontend/src/types/hubProtocol.ts. These tests fail when:
//   (a) a manifest entry has no matching generated C# constant (or a constant is not in the manifest),
//   (b) the generated TypeScript constants do not match the manifest exactly,
//   (c) a hub method of ConexyHub is not declared in the manifest,
//   (d) a C#/TS call site still passes a raw protocol name instead of HubEvents/HubMethods.
//
// They scan only call-site shaped literals (SendAsync/InvokeAsync/On, connection.on/invoke): known
// protocol names are rejected anywhere, and any other literal inside a hub-owning file is rejected as
// "not declared in the manifest". Ordinary strings elsewhere never produce false positives.
internal static class HubProtocolContractTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add(
            "hub protocol: every manifest entry has the matching generated C# constant",
            ManifestMatchesCSharpAsync);
        TestRegistry.Add(
            "hub protocol: generated TypeScript constants match the manifest exactly",
            ManifestMatchesTypeScriptAsync);
        TestRegistry.Add(
            "hub protocol: every ConexyHub public method is listed as a manifest hub method",
            HubMethodsMatchManifestAsync);
        TestRegistry.Add(
            "hub protocol: no raw protocol literals in C#/TS call sites",
            NoRawLiteralsAsync);
    }

    private static readonly string[] RawLiteralAllowlist =
    {
        "frontend/src/types/hubProtocol.ts",
    };

    private static readonly string[] CsharpCallPatterns =
    {
        @"\.SendAsync\s*\(\s*""(?<name>[A-Za-z_][A-Za-z0-9_]*)""",
        @"\.SendCoreAsync\s*\(\s*""(?<name>[A-Za-z_][A-Za-z0-9_]*)""",
        @"\.SendEventAsync\s*\(\s*[A-Za-z_][A-Za-z0-9_.]*\s*,\s*""(?<name>[A-Za-z_][A-Za-z0-9_]*)""",
        @"\.InvokeAsync\s*(?:<[^()]*>)?\s*\(\s*""(?<name>[A-Za-z_][A-Za-z0-9_]*)""",
        @"\.On\s*(?:<[^()]*>)?\s*\(\s*""(?<name>[A-Za-z_][A-Za-z0-9_]*)""",
    };

    private static readonly string[] TypeScriptCallPatterns =
    {
        @"\.(?:on|invoke|invokeHub|invokeIfConnected)\s*(?:<[^()]*>)?\s*\(\s*['""](?<name>[A-Za-z_][A-Za-z0-9_]*)['""]",
    };

    // Files that own hub plumbing are scanned for *every* literal wire name, including a name that was
    // never added to the manifest — a new event must be declared there before it may be used.
    private static readonly Regex CsharpHubMarker = new(
        @"IHubContext<|HubConnection|IClientProxy|ScopeTaggingHubContext|IDeviceToolBridge|IPhoneToolBridge",
        RegexOptions.Compiled);

    private static readonly Regex TypeScriptHubMarker = new(
        @"@microsoft/signalr|invokeHub|invokeIfConnected|connection\.(?:on|invoke)",
        RegexOptions.Compiled);

    private sealed record HubManifest(int Version, string HubPath, List<HubEntry> Entries);

    private sealed record HubEntry(string Name, string Direction, string Kind);

    private static Task ManifestMatchesCSharpAsync()
    {
        var manifest = LoadManifest();

        // The route is single-sourced too: server MapHub, desktop client and web all use HubProtocol.Path.
        var route = typeof(HubProtocol).GetField("Path")?.GetRawConstantValue() as string;
        TestRegistry.Assert(
            route == manifest.HubPath,
            $"HubProtocol.Path is {route ?? "<missing>"} but the manifest says {manifest.HubPath}");

        foreach (var entry in manifest.Entries)
        {
            TestRegistry.Assert(
                entry.Kind is "event" or "hub-method",
                $"{entry.Name}: unknown manifest kind '{entry.Kind}'");
            TestRegistry.Assert(
                entry.Direction == (entry.Kind == "event" ? "server-to-client" : "client-to-server"),
                $"{entry.Name}: direction '{entry.Direction}' does not match kind '{entry.Kind}'");
        }

        CompareCsharpConstants(typeof(HubEvents), "event", manifest.Entries.Where(e => e.Kind == "event"));
        CompareCsharpConstants(typeof(HubMethods), "hub method", manifest.Entries.Where(e => e.Kind == "hub-method"));
        return Task.CompletedTask;
    }

    private static void CompareCsharpConstants(Type container, string label, IEnumerable<HubEntry> entries)
    {
        var constants = container.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && !field.IsInitOnly && field.FieldType == typeof(string))
            .ToDictionary(field => field.Name, field => (string)field.GetRawConstantValue()!, StringComparer.Ordinal);

        AssertSameSet(
            constants.Keys,
            entries.Select(entry => entry.Name),
            $"C# {label} constants on {container.Name}");

        foreach (var (name, value) in constants)
        {
            TestRegistry.Assert(
                value == name,
                $"{container.Name}.{name} must be \"{name}\" (the manifest name), got \"{value}\"");
        }
    }

    private static Task ManifestMatchesTypeScriptAsync()
    {
        var manifest = LoadManifest();
        var path = Path.Combine(RepoRoot(), "frontend", "src", "types", "hubProtocol.ts");
        TestRegistry.Assert(File.Exists(path), $"generated TypeScript protocol file is missing: {path}");
        var source = File.ReadAllText(path);
        TestRegistry.Assert(
            source.Contains("// <auto-generated>", StringComparison.Ordinal),
            "hubProtocol.ts must stay generated (missing the <auto-generated> header)");

        var events = manifest.Entries.Where(entry => entry.Kind == "event").Select(entry => entry.Name).ToList();
        var methods = manifest.Entries.Where(entry => entry.Kind == "hub-method").Select(entry => entry.Name).ToList();

        AssertSameSet(ExtractTsObject(source, "HubEvents"), events, "TypeScript HubEvents");
        AssertSameSet(ExtractTsObject(source, "HubMethods"), methods, "TypeScript HubMethods");
        AssertSameSet(ExtractTsInterfaceProperties(source, "HubEventPayloads"), events, "TypeScript HubEventPayloads");

        var route = Regex.Match(source, @"export const HUB_PATH = '(?<path>[^']+)';");
        TestRegistry.Assert(
            route.Success && route.Groups["path"].Value == manifest.HubPath,
            $"HUB_PATH must equal the manifest hubPath {manifest.HubPath}");
        return Task.CompletedTask;
    }

    private static Task HubMethodsMatchManifestAsync()
    {
        var manifest = LoadManifest();
        var declared = typeof(ConexyHub)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            // Hub lifecycle overrides (OnConnectedAsync/OnDisconnectedAsync) are not client-invokable methods.
            .Where(method => !method.IsSpecialName && method.GetBaseDefinition().DeclaringType == method.DeclaringType)
            .Select(method => method.Name)
            .ToList();
        var expected = manifest.Entries
            .Where(entry => entry.Kind == "hub-method")
            .Select(entry => entry.Name)
            .ToList();

        AssertSameSet(declared, expected, "ConexyHub public hub methods vs manifest");
        return Task.CompletedTask;
    }

    private static Task NoRawLiteralsAsync()
    {
        var manifest = LoadManifest();
        var names = manifest.Entries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        var root = RepoRoot();
        var violations = new List<string>();

        foreach (var directory in new[] { "ConexyAI", "ConexyAI.Desktop", "ConexyAI.Tests" })
            ScanCallSites(root, directory, "*.cs", CsharpCallPatterns, names, violations);
        foreach (var extension in new[] { "*.ts", "*.tsx" })
            ScanCallSites(root, "frontend/src", extension, TypeScriptCallPatterns, names, violations);

        // Second guard: hub-owning files must not grow a literal wire name that simply is not in the
        // manifest yet (tests/fixtures stay on the allowlist like above).
        foreach (var directory in new[] { "ConexyAI", "ConexyAI.Desktop" })
            ScanUndeclaredLiterals(root, directory, "*.cs", CsharpCallPatterns, CsharpHubMarker, names, violations, "C#");
        foreach (var extension in new[] { "*.ts", "*.tsx" })
            ScanUndeclaredLiterals(root, "frontend/src", extension, TypeScriptCallPatterns, TypeScriptHubMarker, names, violations, "TypeScript");

        TestRegistry.Assert(
            violations.Count == 0,
            "raw protocol names must use HubEvents/HubMethods constants:\n  " + string.Join("\n  ", violations.Take(25)));
        return Task.CompletedTask;
    }

    private static void ScanUndeclaredLiterals(
        string root,
        string relativeDirectory,
        string searchPattern,
        IReadOnlyList<string> callPatterns,
        Regex hubMarker,
        IReadOnlySet<string> declaredNames,
        List<string> violations,
        string language)
    {
        var directory = Path.Combine(root, relativeDirectory.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relativePath.Contains("/obj/", StringComparison.Ordinal) ||
                relativePath.Contains("/bin/", StringComparison.Ordinal) ||
                IsAllowlisted(relativePath))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (!hubMarker.IsMatch(text))
                continue;

            foreach (var pattern in callPatterns)
            {
                foreach (Match match in Regex.Matches(text, pattern, RegexOptions.Singleline))
                {
                    var name = match.Groups["name"].Value;
                    if (declaredNames.Contains(name))
                        continue;
                    var line = text[..match.Index].Count(character => character == '\n') + 1;
                    violations.Add(
                        $"{relativePath}:{line}: {language} hub wire name \"{name}\" is not declared in protocol/hub-events.json");
                }
            }
        }
    }

    private static void ScanCallSites(
        string root,
        string relativeDirectory,
        string searchPattern,
        IReadOnlyList<string> callPatterns,
        IReadOnlySet<string> protocolNames,
        List<string> violations)
    {
        var directory = Path.Combine(root, relativeDirectory.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relativePath.Contains("/obj/", StringComparison.Ordinal) ||
                relativePath.Contains("/bin/", StringComparison.Ordinal) ||
                IsAllowlisted(relativePath))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (var pattern in callPatterns)
            {
                foreach (Match match in Regex.Matches(text, pattern, RegexOptions.Singleline))
                {
                    var name = match.Groups["name"].Value;
                    if (!protocolNames.Contains(name))
                        continue;
                    var line = text[..match.Index].Count(character => character == '\n') + 1;
                    violations.Add($"{relativePath}:{line}: \"{name}\" must be a HubEvents/HubMethods constant");
                }
            }
        }
    }

    private static bool IsAllowlisted(string relativePath) =>
        RawLiteralAllowlist.Any(allowed => relativePath.Equals(allowed, StringComparison.OrdinalIgnoreCase)) ||
        relativePath.Contains("/__fixtures__/", StringComparison.Ordinal) ||
        relativePath.EndsWith(".test.ts", StringComparison.Ordinal) ||
        relativePath.EndsWith(".spec.ts", StringComparison.Ordinal) ||
        relativePath.EndsWith(".test.tsx", StringComparison.Ordinal);

    private static HashSet<string> ExtractTsObject(string source, string objectName)
    {
        var match = Regex.Match(
            source,
            $@"export const {Regex.Escape(objectName)} = \{{(?<body>.*?)\}} as const;",
            RegexOptions.Singleline);
        TestRegistry.Assert(
            match.Success,
            $"hubProtocol.ts is missing `export const {objectName} = {{...}} as const;`");
        return ExtractKeys(match.Groups["body"].Value, @"^\s*(?<key>[A-Za-z_][A-Za-z0-9_]*):\s*'[^']+',\s*$", objectName);
    }

    private static HashSet<string> ExtractTsInterfaceProperties(string source, string interfaceName)
    {
        var match = Regex.Match(
            source,
            $@"export interface {Regex.Escape(interfaceName)} \{{(?<body>.*?)\}}",
            RegexOptions.Singleline);
        TestRegistry.Assert(match.Success, $"hubProtocol.ts is missing `export interface {interfaceName} {{...}}`");
        return ExtractKeys(match.Groups["body"].Value, @"^\s*(?<key>[A-Za-z_][A-Za-z0-9_]*):\s*[^;]+;\s*$", interfaceName);
    }

    private static HashSet<string> ExtractKeys(string body, string pattern, string label)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(body, pattern, RegexOptions.Multiline))
        {
            var key = match.Groups["key"].Value;
            TestRegistry.Assert(keys.Add(key), $"hubProtocol.ts has duplicate entries in {label}: {key}");
        }

        TestRegistry.Assert(keys.Count > 0, $"hubProtocol.ts has no entries in {label}");
        return keys;
    }

    private static void AssertSameSet(IEnumerable<string> actual, IEnumerable<string> expected, string label)
    {
        var actualSet = actual.ToHashSet(StringComparer.Ordinal);
        var expectedSet = expected.ToHashSet(StringComparer.Ordinal);
        var missing = expectedSet.Except(actualSet).OrderBy(name => name, StringComparer.Ordinal).ToList();
        var extra = actualSet.Except(expectedSet).OrderBy(name => name, StringComparer.Ordinal).ToList();

        TestRegistry.Assert(missing.Count == 0, $"{label}: missing [{string.Join(", ", missing)}]");
        TestRegistry.Assert(extra.Count == 0, $"{label}: unexpected [{string.Join(", ", extra)}]");
    }

    private static HubManifest LoadManifest()
    {
        var path = ManifestPath();
        TestRegistry.Assert(File.Exists(path), $"hub protocol manifest not found: {path}");

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        TestRegistry.Assert(root.ValueKind == JsonValueKind.Object, "hub protocol manifest must be a JSON object");

        var version = root.TryGetProperty("version", out var versionElement) && versionElement.TryGetInt32(out var parsedVersion)
            ? parsedVersion
            : 0;
        TestRegistry.Assert(version == 1, $"unsupported hub protocol manifest version {version}");

        var hubPath = root.TryGetProperty("hubPath", out var pathElement) ? pathElement.GetString() ?? "" : "";
        TestRegistry.Assert(hubPath.Length > 0, "hub protocol manifest needs a hubPath");

        TestRegistry.Assert(
            root.TryGetProperty("entries", out var entriesElement) && entriesElement.ValueKind == JsonValueKind.Array,
            "hub protocol manifest needs an entries array");

        var entries = new List<HubEntry>();
        foreach (var item in entriesElement.EnumerateArray())
        {
            entries.Add(new HubEntry(
                item.GetProperty("name").GetString() ?? "",
                item.GetProperty("direction").GetString() ?? "",
                item.GetProperty("kind").GetString() ?? ""));
        }

        TestRegistry.Assert(entries.Count > 0, "hub protocol manifest has no entries");
        TestRegistry.Assert(
            entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() == entries.Count,
            "hub protocol manifest has duplicate entry names");
        return new HubManifest(version, hubPath, entries);
    }

    private static string ManifestPath()
    {
        // ConexyAI.Tests copies the manifest next to the test binary; fall back to the checkout for
        // direct runs where the copy step did not happen.
        var copied = Path.Combine(AppContext.BaseDirectory, "protocol", "hub-events.json");
        return File.Exists(copied) ? copied : Path.Combine(RepoRoot(), "protocol", "hub-events.json");
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ConexyAI.sln")))
                return directory.FullName;
        }

        throw new InvalidOperationException(
            "Cannot find the repository root (ConexyAI.sln) above " + AppContext.BaseDirectory);
    }
}

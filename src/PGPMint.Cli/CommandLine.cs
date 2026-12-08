namespace PGPMint.Cli;

internal sealed record CommandLine(string Command, IReadOnlyDictionary<string, string> Options)
{
    internal string? Get(string name) => Options.GetValueOrDefault(name);
    internal bool Has(string name) => Options.ContainsKey(name);
    internal int Number(string name, int fallback) => Get(name) is { } value ? int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : fallback;
    internal PGPMint.Core.Search.KeyIdPattern ParsePattern(string? fallback = null) =>
        PGPMint.Core.Search.KeyIdPattern.Parse(
            Get("pattern") ?? fallback ?? throw new ArgumentException("Search requires --pattern."),
            matchAnywhere: Has("anywhere"),
            structureMode: ParseStructureMode(Get("structure")) ?? PGPMint.Core.Search.KeyIdStructureMode.None);

    internal static CommandLine Parse(string[] args)
    {
        string command = args.FirstOrDefault() ?? "help";
        if (command is "--help" or "-h") command = "help";
        else if (command is "--version" or "-v") command = "version";
        string[] allowed = command switch
        {
            "devices" => ["json", "backend"],
            "verify" => ["backend", "device", "workgroup"],
            "benchmark" => ["backend", "device", "workgroup", "seconds", "rounds", "pattern", "anywhere", "structure", "mode", "timestamps"],
            "curve" => ["backend", "device", "workgroup", "pattern", "anywhere", "structure", "settle-seconds", "measure-seconds", "stability-seconds", "cooldown-seconds", "cooldown-temp", "no-cooldown", "out", "out-csv", "out-json", "upload", "no-upload", "data-dir", "password-stdin"],
            "diag" => ["backend", "device", "workgroup", "pattern", "anywhere", "structure", "ladder", "use-desktop-config", "cooldown-seconds", "cooldown-temp", "no-cooldown", "calibration-seconds", "run-seconds", "ab-seconds", "skip-ab", "out-dir"],
            "search" => ["backend", "device", "pattern", "anywhere", "structure", "ladder", "data-dir", "seconds", "password-stdin", "tier", "max-temp", "keep-running", "status-interval", "json", "on-hit-exec", "since", "until"],
            "export" => ["key", "name", "email", "output", "data-dir", "password-stdin", "no-encrypt-subkey", "expires"],
            "sync" => ["export", "import", "progress-only", "data-dir", "windows-dpapi", "password-stdin"],
            "help" or "version" or "metal-source" => [],
            _ => throw new ArgumentException("Unknown command. Run pgpmint --help.")
        };
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Expected a named option.");
            string name = args[i][2..];
            if (!allowed.Contains(name)) throw new ArgumentException($"Unsupported option --{name}.");
            string value = "true";
            if (name is not ("json" or "password-stdin" or "keep-running" or "progress-only" or "windows-dpapi" or "no-encrypt-subkey" or "anywhere" or "ladder" or "use-desktop-config" or "no-cooldown" or "skip-ab" or "no-upload"))
            {
                if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Missing value for --{name}.");
                value = args[i];
            }
            if (name == "pattern" && options.TryGetValue(name, out string? existingPattern))
            {
                options[name] = $"{existingPattern},{value}";
            }
            else if (!options.TryAdd(name, value))
            {
                throw new ArgumentException($"Duplicate option --{name}.");
            }
        }
        foreach (string name in new[] { "seconds", "rounds", "timestamps", "workgroup", "status-interval", "settle-seconds", "measure-seconds", "stability-seconds", "cooldown-seconds", "calibration-seconds", "run-seconds", "ab-seconds" })
            if (options.TryGetValue(name, out string? value) &&
                (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int number) || number <= 0))
                throw new ArgumentException($"--{name} requires a positive integer.");
        if (options.TryGetValue("tier", out string? tier) && ParseTier(tier) is null)
            throw new ArgumentException("Tier must be eco, balanced, efficiency or max.");
        if (options.TryGetValue("max-temp", out string? maxTempRaw))
        {
            if (!int.TryParse(maxTempRaw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int temp) ||
                PGPMint.Core.Search.ThermalGuardController.NormalizeLimit(temp) is null)
                throw new ArgumentException($"--max-temp must be an integer between {PGPMint.Core.Search.ThermalGuardController.MinTemperatureLimitCelsius} and {PGPMint.Core.Search.ThermalGuardController.MaxTemperatureLimitCelsius}.");
        }
        if (options.TryGetValue("cooldown-temp", out string? cooldownTempRaw))
        {
            if (!int.TryParse(cooldownTempRaw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int ctemp) ||
                ctemp is < 25 or > 95)
                throw new ArgumentException("--cooldown-temp must be an integer between 25 and 95.");
        }
        if (options.TryGetValue("on-hit-exec", out string? hookExec))
            HitHookRunner.ValidateExecutablePath(hookExec);
        if (options.TryGetValue("since", out string? sinceRaw) || options.TryGetValue("until", out _))
        {
            uint? sinceTs = null;
            uint? untilTs = null;
            if (sinceRaw is not null && !PGPMint.Core.Search.CreationTimestampRange.TryParseInput(sinceRaw, out sinceTs))
                throw new ArgumentException("--since must be YYYY-MM-DD or a valid Unix timestamp.");
            if (options.TryGetValue("until", out string? untilRaw) && !PGPMint.Core.Search.CreationTimestampRange.TryParseInput(untilRaw, out untilTs))
                throw new ArgumentException("--until must be YYYY-MM-DD or a valid Unix timestamp.");
            PGPMint.Core.Search.CreationTimestampRange.Validate(sinceTs, untilTs, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        if (options.TryGetValue("expires", out string? expiresRaw) &&
            !PGPMint.Core.Crypto.OpenPgpArmorExporter.TryParseExpirationInput(expiresRaw, DateTimeOffset.UtcNow, out _))
            throw new ArgumentException("--expires must be 'never', YYYY-MM-DD (future UTC date), Nd, or Ny.");
        if (options.TryGetValue("backend", out string? backend) && backend is not ("auto" or "vulkan" or "opencl" or "metal"))
            throw new ArgumentException("Backend must be auto, vulkan, opencl or metal.");
        if (options.TryGetValue("workgroup", out string? group) && group is not ("64" or "128" or "256"))
            throw new ArgumentException("Workgroup must be 64, 128 or 256.");
        if (options.TryGetValue("upload", out string? uploadMode) && uploadMode is not ("github" or "anonymous"))
            throw new ArgumentException("--upload must be github or anonymous.");
        if (options.ContainsKey("upload") && options.ContainsKey("no-upload"))
            throw new ArgumentException("--upload cannot be combined with --no-upload.");
        if (options.TryGetValue("mode", out string? mode) && mode is not ("find-one" or "enumerate-all"))
            throw new ArgumentException("Mode must be find-one or enumerate-all.");
        if (options.TryGetValue("structure", out string? structure) && ParseStructureMode(structure) is null)
            throw new ArgumentException("Structure must be none, twin or pal.");
        if (command == "search" && !options.ContainsKey("pattern")) throw new ArgumentException("Search requires --pattern.");
        if (command == "export" && (!options.ContainsKey("key") || !options.ContainsKey("name") || !options.ContainsKey("output")))
            throw new ArgumentException("Export requires --key, --name and --output.");
        if (command == "sync")
        {
            bool hasExp = options.ContainsKey("export");
            bool hasImp = options.ContainsKey("import");
            if (hasExp == hasImp)
                throw new ArgumentException("Sync requires exactly one of --export or --import.");
            if (options.ContainsKey("windows-dpapi") && options.ContainsKey("data-dir"))
                throw new ArgumentException("--windows-dpapi cannot be combined with --data-dir.");
        }
        return new(command, options);
    }

    internal static PGPMint.Core.Search.PowerTier? ParseTier(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "eco" => PGPMint.Core.Search.PowerTier.Eco,
        "balanced" => PGPMint.Core.Search.PowerTier.Balanced,
        "efficiency" => PGPMint.Core.Search.PowerTier.Efficiency,
        "max" => PGPMint.Core.Search.PowerTier.Max,
        _ => null
    };

    internal static PGPMint.Core.Search.KeyIdStructureMode? ParseStructureMode(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "none" => PGPMint.Core.Search.KeyIdStructureMode.None,
        "twin" => PGPMint.Core.Search.KeyIdStructureMode.Twin,
        "pal" or "palindrome" => PGPMint.Core.Search.KeyIdStructureMode.Palindrome,
        _ => null
    };
}

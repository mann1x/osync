using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace osync
{
    /// <summary>
    /// The model's own parameters (the modelfile's PARAMETER lines: context size, sampling, xOllama's think budget):
    /// the table manage's parameter editor lists, reading them from /api/show, checking typed values, and the
    /// /api/create body that saves them, as a new tag or over the model.
    /// A change or an addition is a create FROM the model with the changed parameters, which the server merges into
    /// the ones the model has, and keeps every other part (weights, template, xOllama settings) as it is. A removal
    /// cannot be merged: it rebuilds the model from its manifest (<see cref="ModelRecreate"/>), so it needs the
    /// server's models directory on this machine.
    /// </summary>
    internal static class ModelParameters
    {
        public enum Kind { Int, Float, Text, TextList, Bool, ThinkBudget }

        /// <summary>A parameter the editor offers: its name, value type, group and a one-line help.</summary>
        public sealed record Definition(string Name, Kind Kind, string Group, string Help, bool XOllamaOnly = false);

        /// <summary>The names a think budget can be written as, smallest first (xOllama's ThinkBudgetShares), and its alias.</summary>
        public static readonly string[] ThinkBudgetShares = { "minimal", "low", "medium", "high", "max" };
        private static readonly string[] ThinkBudgetAliases = { "xhigh" };

        /// <summary>
        /// Every parameter the editor lists, in its order. The names and types are Ollama's (and xOllama's) Options;
        /// typical_p is left out (xOllama refuses it as a model parameter).
        /// </summary>
        public static readonly Definition[] All =
        {
            new("num_ctx", Kind.Int, "Context",
                "Context window in tokens: how much text the model sees at once (prompt, history and answer). More needs more memory. Unset: the server decides."),
            new("num_predict", Kind.Int, "Context",
                "Most tokens an answer may have (-1 = no limit). Unset: no limit."),
            new("num_keep", Kind.Int, "Context",
                "Tokens of the prompt kept when the context is full and older text is dropped."),
            new("temperature", Kind.Float, "Sampling",
                "Randomness: lower is more focused and repeatable, higher is more creative (Ollama's default 0.8)."),
            new("top_k", Kind.Int, "Sampling",
                "Samples only from the K most likely tokens; lower is more conservative (default 40)."),
            new("top_p", Kind.Float, "Sampling",
                "Samples from the smallest set of tokens whose probabilities add up to P (default 0.9)."),
            new("min_p", Kind.Float, "Sampling",
                "Drops tokens less likely than P times the most likely one (default 0.0, off)."),
            new("repeat_penalty", Kind.Float, "Sampling",
                "How strongly repetitions are penalized: 1.0 is off, 1.1 is mild."),
            new("repeat_last_n", Kind.Int, "Sampling",
                "How many recent tokens the repeat penalty looks at (0 = off, -1 = the whole context; default 64)."),
            new("presence_penalty", Kind.Float, "Sampling",
                "Penalizes any token that already appeared, encouraging new topics (0 = off)."),
            new("frequency_penalty", Kind.Float, "Sampling",
                "Penalizes tokens by how often they appeared (0 = off)."),
            new("seed", Kind.Int, "Sampling",
                "Random seed: the same seed and prompt give the same answer (0 = random)."),
            new("stop", Kind.TextList, "Sampling",
                "Stop sequences: the answer ends where one appears. Several are separated by spaces, quote one with spaces: \"<|im_end|>\" \"User:\""),
            new("think_budget", Kind.ThinkBudget, "Thinking",
                "Bounds the tokens spent thinking: a count (8192) or a share of the response room: minimal, low, medium, high, max (1/16, 1/8, 1/4, 1/2, 4/5).",
                XOllamaOnly: true),
            new("think_budget_message", Kind.Text, "Thinking",
                "Written into the thinking just before the budget closes it, so the model answers instead of being cut off.",
                XOllamaOnly: true),
            new("draft_num_predict", Kind.Int, "Speculative",
                "Tokens the draft model (or MTP) proposes per step; 0 turns speculative decoding off.",
                XOllamaOnly: true),
            new("num_batch", Kind.Int, "Runner",
                "Prompt tokens processed per batch (default 512): more is faster and uses more memory."),
            new("num_gpu", Kind.Int, "Runner",
                "Layers offloaded to the GPU (unset: as many as fit; 0 = CPU only)."),
            new("main_gpu", Kind.Int, "Runner",
                "The GPU that keeps the small tensors when the model is split across GPUs."),
            new("num_thread", Kind.Int, "Runner",
                "CPU threads (unset: the server picks the physical cores)."),
            new("use_mmap", Kind.Bool, "Runner",
                "Maps the model file instead of reading it (true/false)."),
        };

        public static Definition? Find(string name) => All.FirstOrDefault(d => d.Name == name);

        /// <summary>
        /// The definition of <paramref name="name"/>, or for a parameter the table does not list (a model can state an
        /// older one) one whose type follows the value it has, so it can still be changed or removed.
        /// </summary>
        public static Definition DefinitionOf(string name, object? value) => Find(name) ?? new Definition(name, value switch
        {
            long or int => Kind.Int,
            double or float => Kind.Float,
            bool => Kind.Bool,
            string => Kind.Text,
            System.Collections.IEnumerable => Kind.TextList,
            _ => Kind.Text
        }, "Other", "A parameter this list does not describe: osync keeps it unless you change or remove it.");

        /// <summary>The parameters offered on a server: xOllama's own only on xOllama.</summary>
        public static IEnumerable<Definition> For(bool xollama) => All.Where(d => xollama || !d.XOllamaOnly);

        /// <summary>The parameters a model states, from the "parameters" text of /api/show (stop collects every value).</summary>
        public static Dictionary<string, object> FromShow(string? parametersText) =>
            string.IsNullOrWhiteSpace(parametersText)
                ? new Dictionary<string, object>()
                : RelayCopy.ParseParameters(parametersText);

        /// <summary>A value as the editor shows it and takes it back: a list as quoted items, a number in invariant form.</summary>
        public static string Format(object? value) => value switch
        {
            null => "",
            string s => s,
            bool b => b ? "true" : "false",
            double d => d.ToString("0.############", CultureInfo.InvariantCulture),
            float f => ((double)f).ToString("0.######", CultureInfo.InvariantCulture),
            IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
            System.Collections.IEnumerable list => string.Join(" ", list.Cast<object>().Select(o => Quote(Format(o)))),
            _ => value.ToString() ?? ""
        };

        private static string Quote(string item) =>
            item.Length > 0 && !item.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'') ? item : "\"" + item.Replace("\"", "\\\"") + "\"";

        /// <summary>
        /// Reads a typed value. True with the value to save, or with null when the text is empty (the parameter is
        /// to be removed); false with the reason when it is not a valid value.
        /// </summary>
        public static bool TryParse(Definition definition, string text, out object? value, out string error)
        {
            value = null;
            error = "";
            text = text.Trim();
            if (text.Length == 0) return true;
            var inv = CultureInfo.InvariantCulture;
            switch (definition.Kind)
            {
                case Kind.Int:
                    if (long.TryParse(text, NumberStyles.AllowLeadingSign, inv, out var n))
                    {
                        value = n;
                        return true;
                    }
                    error = $"{definition.Name} takes a whole number, such as {Example(definition)}.";
                    return false;
                case Kind.Float:
                    if (double.TryParse(text, NumberStyles.Float, inv, out var d) && double.IsFinite(d))
                    {
                        value = d;
                        return true;
                    }
                    error = $"{definition.Name} takes a number with a dot for decimals, such as {Example(definition)}.";
                    return false;
                case Kind.Bool:
                    if (text.ToLowerInvariant() is "true" or "on" or "yes" or "1") { value = true; return true; }
                    if (text.ToLowerInvariant() is "false" or "off" or "no" or "0") { value = false; return true; }
                    error = $"{definition.Name} takes true or false.";
                    return false;
                case Kind.ThinkBudget:
                    if (long.TryParse(text, NumberStyles.None, inv, out var tokens))
                    {
                        if (tokens > 0)
                        {
                            value = tokens;
                            return true;
                        }
                        error = "think_budget takes a number of tokens greater than 0 (leave it empty for no bound).";
                        return false;
                    }
                    var share = text.ToLowerInvariant();
                    if (ThinkBudgetShares.Contains(share) || ThinkBudgetAliases.Contains(share))
                    {
                        value = share;
                        return true;
                    }
                    error = $"think_budget takes a number of tokens (8192) or one of {string.Join(", ", ThinkBudgetShares)}.";
                    return false;
                case Kind.TextList:
                    var items = XOllamaTweak.SplitFlags(text);
                    if (items == null)
                    {
                        error = "A quote is not closed.";
                        return false;
                    }
                    items = items.Where(i => i.Length > 0).ToList();
                    if (items.Count == 0) return true;
                    value = items;
                    return true;
                default:
                    value = text;
                    return true;
            }
        }

        private static string Example(Definition definition) => definition.Name switch
        {
            "num_ctx" => "32768",
            "temperature" => "0.7",
            "top_p" => "0.9",
            "min_p" => "0.05",
            "repeat_penalty" => "1.1",
            _ => definition.Kind == Kind.Float ? "0.5" : "42"
        };

        /// <summary>Whether two values are the same parameter value (a number read back from /api/show is a long or a double).</summary>
        public static bool SameValue(object? a, object? b) => Format(a) == Format(b);

        /// <summary>
        /// The parameters a save leaves the model with: <paramref name="current"/> with <paramref name="edits"/> applied
        /// (a null edit removes the parameter).
        /// </summary>
        public static Dictionary<string, object> Apply(IReadOnlyDictionary<string, object> current, IReadOnlyDictionary<string, object?> edits)
        {
            var result = new Dictionary<string, object>(current);
            foreach (var (name, value) in edits)
            {
                if (value == null) result.Remove(name);
                else result[name] = value;
            }
            return result;
        }

        /// <summary>The edits that change something: a different value, a new parameter, or the removal of one the model has.</summary>
        public static Dictionary<string, object?> Changes(IReadOnlyDictionary<string, object> current, IReadOnlyDictionary<string, object?> edits) =>
            edits.Where(e => e.Value == null ? current.ContainsKey(e.Key) : !current.TryGetValue(e.Key, out var old) || !SameValue(old, e.Value))
                .ToDictionary(e => e.Key, e => e.Value);

        /// <summary>
        /// The /api/create body that saves additions and changes (no removal): a create FROM <paramref name="source"/>
        /// with only the changed parameters, which the server merges into the ones the model has.
        /// </summary>
        public static Dictionary<string, object> MergeRequest(string destination, string source, IReadOnlyDictionary<string, object?> changes)
        {
            if (changes.Any(c => c.Value == null))
                throw new InvalidOperationException("a removal cannot be merged: rebuild the model from its manifest");
            return new Dictionary<string, object>
            {
                ["model"] = destination,
                ["from"] = source,
                ["parameters"] = changes.ToDictionary(c => c.Key, c => c.Value!),
                ["stream"] = false
            };
        }

        /// <summary>
        /// The /api/create body that rebuilds the model from its manifest with exactly <paramref name="parameters"/>
        /// (none: the copy has no parameters layer): what a removal needs, since a create FROM the model keeps every
        /// parameter it does not name.
        /// </summary>
        public static Dictionary<string, object> RebuildRequest(string destination, byte[] manifest, Func<string, byte[]?> readBlob,
            JsonElement? show, IReadOnlyDictionary<string, object> parameters)
        {
            var request = ModelRecreate.BuildCreateRequest(destination, manifest, readBlob, show);
            request.Remove("parameters");
            if (parameters.Count > 0) request["parameters"] = new Dictionary<string, object>(parameters);
            return request;
        }

        /// <summary>
        /// The manifest of <paramref name="model"/> in <paramref name="modelsDir"/> when it is the one the server lists:
        /// the digest the server reports for the model is the SHA-256 of the manifest file, so another models
        /// directory (or a stale copy) is never mistaken for the server's. Null when it is not there or not the same.
        /// </summary>
        public static byte[]? ServerManifest(string modelsDir, string model, string serverDigest)
        {
            try
            {
                if (string.IsNullOrEmpty(serverDigest) || !Directory.Exists(modelsDir)) return null;
                var path = ModelStore.FindManifest(modelsDir, model);
                if (path == null) return null;
                var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
                var expected = serverDigest.StartsWith("sha256:", StringComparison.Ordinal) ? serverDigest[7..] : serverDigest;
                if (!digest.StartsWith(expected.ToLowerInvariant(), StringComparison.Ordinal)) return null;
                return ModelStore.ReadModelManifest(modelsDir, path, out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
            {
                return null;
            }
        }

        private static readonly Regex TagPattern = new("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$", RegexOptions.Compiled);

        /// <summary>Why <paramref name="name"/> is not a model name a create accepts, or null when it is.</summary>
        public static string? NameError(string name)
        {
            name = name.Trim();
            if (name.Length == 0) return "Type the name of the new model, such as qwen3:8b-ctx32k.";
            if (name.Any(char.IsWhiteSpace)) return "A model name has no spaces.";
            if (ModelStore.Parse(name) is not { } parsed) return $"'{name}' is not a model name (model:tag).";
            if (!TagPattern.IsMatch(parsed.Tag)) return $"'{parsed.Tag}' is not a valid tag: letters, digits, '_', '.' and '-'.";
            return null;
        }

        /// <summary>Two names of the same model ("qwen3" and "qwen3:latest").</summary>
        public static bool SameModel(string a, string b) =>
            ModelStore.Parse(a) is { } x && ModelStore.Parse(b) is { } y &&
            string.Equals(x.Display, y.Display, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A name for the new tag that says what changed: the source's tag with "-ctx32k" when only the context
        /// changes ("qwen3:8b" → "qwen3:8b-ctx32k"), "-think-high" for only a think budget, "-custom" otherwise.
        /// </summary>
        public static string SuggestName(string source, IReadOnlyDictionary<string, object?> changes)
        {
            var trimmed = source.Trim();
            var colon = trimmed.LastIndexOf(':');
            var hasTag = colon > trimmed.LastIndexOf('/');
            var baseName = hasTag ? trimmed[..colon] : trimmed;
            var tag = hasTag ? trimmed[(colon + 1)..] : "latest";
            string suffix;
            if (changes.Count == 1 && changes.TryGetValue("num_ctx", out var ctx) && ctx is long n && n > 0)
                suffix = "ctx" + (n % 1024 == 0 ? $"{n / 1024}k" : n.ToString(CultureInfo.InvariantCulture));
            else if (changes.Count == 1 && changes.TryGetValue("think_budget", out var budget) && budget != null)
                suffix = "think-" + Format(budget);
            else
                suffix = "custom";
            return $"{baseName}:{tag}-{suffix}";
        }

        /// <summary>Posts a create body (stream off); throws with the server's error text when it fails.</summary>
        public static async Task CreateAsync(string serverUrl, Dictionary<string, object> request, string? apiKey, CancellationToken cancellationToken)
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromHours(1) };
            using var message = new HttpRequestMessage(HttpMethod.Post, $"{serverUrl.TrimEnd('/')}/api/create")
            {
                Content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json")
            };
            if (apiKey != null) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await client.SendAsync(message, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode || text.Contains("\"error\""))
            {
                string reason = text;
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.TryGetProperty("error", out var e)) reason = e.ToString();
                }
                catch (JsonException) { }
                throw new InvalidOperationException($"the server refused the create: {(int)response.StatusCode} {reason}".Trim());
            }
        }

        /// <summary>The parameters line of a summary: "num_ctx 32768, temperature removed".</summary>
        public static string Describe(IReadOnlyDictionary<string, object?> changes) =>
            string.Join(", ", changes.OrderBy(c => Array.FindIndex(All, d => d.Name == c.Key) is var i && i < 0 ? int.MaxValue : i)
                .Select(c => c.Value == null ? $"{c.Key} removed" : $"{c.Key} {Format(c.Value)}"));
    }
}

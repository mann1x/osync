using System.Text;
using System.Text.RegularExpressions;

namespace osync
{
    /// <summary>
    /// osync's PowerShell tab completion: the profile block `osync install` writes, and the cleanup of every block an
    /// earlier osync left behind. Older versions wrote blocks without the START/END markers, or with no header at all,
    /// and some registered a cmdlet-style completer (no -Native) that never applies to osync.exe, so those copies piled up
    /// in the profiles and Tab did nothing in Windows PowerShell 5.1. Pure text logic, unit-tested.
    /// </summary>
    internal static class PowerShellCompletion
    {
        public const string StartMarker = "# osync PowerShell completion - START";
        public const string EndMarker = "# osync PowerShell completion - END";

        /// <summary>A profile file of one edition: CurrentUserCurrentHost or CurrentUserAllHosts (profile.ps1).</summary>
        public readonly record struct ProfileFile(string Edition, string Path, bool CurrentHost);

        // Any completer osync ever registered for itself, with or without -Native
        private static readonly Regex Completer = new(
            @"^[ \t]*Register-ArgumentCompleter\b[^\r\n]*-CommandName\s+['""]?osync(\.exe)?['""]?(?![\w.-])",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);

        // The helper function the old and current blocks define before the completer
        private static readonly Regex HelperFunction = new(
            @"^[ \t]*function\s+Get-(Osync|Ollama)Models\b",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);

        // Comment lines of a block osync wrote (headers and section comments), taken along when a block is removed
        private static readonly Regex OsyncComment = new(
            @"^[ \t]*#.*(osync|ollama|automatically installed|argument completer)",
            RegexOptions.IgnoreCase);

        /// <summary>
        /// The profile files of every PowerShell edition, both CurrentUserCurrentHost and CurrentUserAllHosts. Windows has
        /// Windows PowerShell 5.1 (Documents\WindowsPowerShell) and PowerShell 7+ (Documents\PowerShell); elsewhere only
        /// PowerShell 7+ (~/.config/powershell).
        /// </summary>
        public static IReadOnlyList<ProfileFile> ProfileFiles(bool isWindows, string documentsDir, string homeDir)
        {
            var files = new List<ProfileFile>();
            void Add(string edition, string dir)
            {
                files.Add(new ProfileFile(edition, System.IO.Path.Combine(dir, "Microsoft.PowerShell_profile.ps1"), true));
                files.Add(new ProfileFile(edition, System.IO.Path.Combine(dir, "profile.ps1"), false));
            }
            if (isWindows)
            {
                Add("PowerShell", System.IO.Path.Combine(documentsDir, "PowerShell"));
                Add("Windows PowerShell", System.IO.Path.Combine(documentsDir, "WindowsPowerShell"));
            }
            else
            {
                Add("PowerShell", System.IO.Path.Combine(homeDir, ".config", "powershell"));
            }
            return files;
        }

        /// <summary>Number of osync completers registered in a profile, current or legacy.</summary>
        public static int CountCompleters(string content) => Completer.Matches(content).Count;

        /// <summary>
        /// Whether the profile holds exactly the current block: one START/END block with a -Native completer, and no other
        /// osync completer anywhere.
        /// </summary>
        public static bool HasCurrentBlock(string content)
        {
            int start = content.IndexOf(StartMarker, StringComparison.Ordinal);
            if (start < 0) return false;
            int end = content.IndexOf(EndMarker, start, StringComparison.Ordinal);
            if (end < 0) return false;
            var block = content.Substring(start, end - start);
            return CountCompleters(content) == 1 &&
                   Regex.IsMatch(block, @"Register-ArgumentCompleter\s+-Native\s+-CommandName\s+osync\b", RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// Removes every osync completion block: START/END blocks, and legacy blocks found by their completer, from the
        /// osync comment lines and helper function before it to the end of its scriptblock. Text that is not osync's is kept.
        /// </summary>
        public static string RemoveBlocks(string content, out int removed)
        {
            removed = 0;
            string newline = content.Contains("\r\n") ? "\r\n" : "\n";

            // Current format: START ... END
            while (true)
            {
                int start = content.IndexOf(StartMarker, StringComparison.Ordinal);
                if (start < 0) break;
                int end = content.IndexOf(EndMarker, start, StringComparison.Ordinal);
                if (end < 0)
                {
                    // START without END: let the completer scan below find its end
                    content = content.Remove(start, StartMarker.Length).Insert(start, "# osync PowerShell completion");
                    break;
                }
                content = Cut(content, LineStart(content, start), LineEnd(content, end + EndMarker.Length));
                removed++;
            }

            // Legacy formats, anchored on the completer
            int searchFrom = 0;
            while (true)
            {
                var match = Completer.Match(content, searchFrom);
                if (!match.Success) break;
                int blockEnd = ScriptBlockEnd(content, match.Index + match.Length);
                if (blockEnd < 0)
                {
                    // Unbalanced: leave it alone rather than cut into the user's code
                    searchFrom = match.Index + match.Length;
                    continue;
                }

                int start = LineStart(content, match.Index);
                // The helper function between the previous kept text and this completer belongs to the block
                var helper = HelperFunction.Matches(content.Substring(0, start)).LastOrDefault();
                if (helper != null && helper.Index >= searchFrom)
                    start = helper.Index;
                start = ExtendOverOsyncComments(content, start, searchFrom);

                content = Cut(content, start, LineEnd(content, blockEnd));
                searchFrom = Math.Min(start, content.Length);
                removed++;
            }

            // Tidy the seams: no runs of blank lines where blocks were, no trailing blank lines
            if (removed > 0)
            {
                content = Regex.Replace(content, @"(\r?\n)([ \t]*\r?\n){2,}", newline + newline);
                content = content.TrimEnd('\r', '\n', ' ', '\t');
                if (content.Length > 0) content += newline;
            }
            return content;
        }

        /// <summary>The profile with the current block appended once, after every older osync block was removed.</summary>
        public static string Install(string content, out int removed)
        {
            content = RemoveBlocks(content, out removed);
            string newline = content.Contains("\r\n") || content.Length == 0 ? "\r\n" : "\n";
            string block = Script.Replace("\r\n", "\n").Replace("\n", newline);
            return content.Length == 0 ? block + newline : content + newline + block + newline;
        }

        /// <summary>
        /// Reads a profile keeping its encoding: a BOM is kept; a file without one is UTF-8 when it decodes as UTF-8,
        /// otherwise Latin-1, which writes the user's ANSI bytes back unchanged (the osync block is ASCII).
        /// </summary>
        public static (string text, Encoding encoding) ReadProfile(string path)
        {
            var bytes = File.ReadAllBytes(path);
            foreach (var bom in new Encoding[] { new UTF8Encoding(true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true) })
            {
                var preamble = bom.GetPreamble();
                if (bytes.AsSpan().StartsWith(preamble))
                    return (bom.GetString(bytes, preamble.Length, bytes.Length - preamble.Length), bom);
            }
            try
            {
                return (new UTF8Encoding(false, true).GetString(bytes), new UTF8Encoding(false));
            }
            catch (DecoderFallbackException)
            {
                return (Encoding.Latin1.GetString(bytes), Encoding.Latin1);
            }
        }

        public static void WriteProfile(string path, string text, Encoding encoding) => File.WriteAllText(path, text, encoding);

        private static string Cut(string content, int start, int end) => content.Remove(start, end - start);

        private static int LineStart(string content, int index)
        {
            int nl = index > 0 ? content.LastIndexOf('\n', index - 1) : -1;
            return nl + 1;
        }

        /// <summary>Index just after the end of the line holding <paramref name="index"/> (its newline included).</summary>
        private static int LineEnd(string content, int index)
        {
            int nl = content.IndexOf('\n', Math.Min(index, content.Length));
            return nl < 0 ? content.Length : nl + 1;
        }

        /// <summary>Moves a block start up over the osync comment lines (and blank lines between them) right above it.</summary>
        private static int ExtendOverOsyncComments(string content, int start, int limit)
        {
            int result = start;
            int cursor = start;
            while (cursor > limit)
            {
                int prevStart = LineStart(content, cursor - 1);
                if (prevStart < limit) break;
                var line = content.Substring(prevStart, cursor - prevStart).TrimEnd('\r', '\n');
                if (OsyncComment.IsMatch(line))
                    result = prevStart;
                else if (line.Trim().Length != 0)
                    break;
                cursor = prevStart;
            }
            return result;
        }

        /// <summary>
        /// Index of the '}' that closes the scriptblock opening on the completer line (at or after <paramref name="from"/>),
        /// skipping strings and comments; the end of that line when it opens none; -1 when the braces do not balance.
        /// </summary>
        internal static int ScriptBlockEnd(string s, int from)
        {
            int depth = 0;
            bool started = false;
            for (int i = from; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '`':
                        i++;
                        break;
                    case '#':
                        i = s.IndexOf('\n', i);
                        if (i < 0) return started ? -1 : s.Length - 1;
                        if (!started && !LineContinues(s, i)) return i - 1;
                        break;
                    case '<' when i + 1 < s.Length && s[i + 1] == '#':
                        i = s.IndexOf("#>", i + 2, StringComparison.Ordinal);
                        if (i < 0) return -1;
                        i++;
                        break;
                    case '\'':
                        i = SkipString(s, i, '\'');
                        if (i < 0) return -1;
                        break;
                    case '"':
                        i = SkipString(s, i, '"');
                        if (i < 0) return -1;
                        break;
                    case '{':
                        depth++;
                        started = true;
                        break;
                    case '}':
                        if (!started) return -1;
                        depth--;
                        if (depth == 0) return i;
                        break;
                    case '\n' when !started:
                        // No scriptblock on the completer line (e.g. -ScriptBlock $completer): the statement is that line
                        if (!LineContinues(s, i)) return i - 1;
                        break;
                }
            }
            return started ? -1 : s.Length - 1;
        }

        private static bool LineContinues(string s, int newline)
        {
            int i = newline - 1;
            if (i >= 0 && s[i] == '\r') i--;
            while (i >= 0 && (s[i] == ' ' || s[i] == '\t')) i--;
            return i >= 0 && s[i] == '`';
        }

        /// <summary>Index of the closing quote of the string opening at <paramref name="open"/> ('' or "" and `" escapes).</summary>
        private static int SkipString(string s, int open, char quote)
        {
            for (int i = open + 1; i < s.Length; i++)
            {
                if (quote == '"' && s[i] == '`') { i++; continue; }
                if (s[i] == quote)
                {
                    if (i + 1 < s.Length && s[i + 1] == quote) { i++; continue; }
                    return i;
                }
            }
            return -1;
        }

        /// <summary>The block written to the profile; works in Windows PowerShell 5.1 and PowerShell 7+.</summary>
        public const string Script = """
# osync PowerShell completion - START
# This script is automatically installed by 'osync install' (Windows PowerShell 5.1 and PowerShell 7+)

# Models for completion, from `osync ls` on the local server or on -ServerUrl.
# Cached for 30 seconds per server so that Tab stays instant (a remote list goes over the network).
$global:OsyncCompletionCache = @{}
function Get-OsyncModels {
    param(
        [string]$ServerUrl = ""
    )

    $cacheKey = if ($ServerUrl) { $ServerUrl } else { "." }
    $cached = $global:OsyncCompletionCache[$cacheKey]
    if ($cached -and ((Get-Date) - $cached.Time).TotalSeconds -lt 30) {
        return $cached.Models
    }

    $models = @()
    try {
        # Not $args: that is PowerShell's automatic variable
        $osyncArgs = @("ls")
        if ($ServerUrl) {
            $osyncArgs += @("-d", $ServerUrl)
        }

        $output = & osync @osyncArgs 2>$null

        if ($output -and $output.Count -gt 0) {
            # Skip first 3 lines (version line, blank line, header line)
            $models = @($output | Select-Object -Skip 3 | ForEach-Object {
                # Extract model name from the line (first column)
                if ($_ -match '^\s*(\S+)') {
                    $matches[1]
                }
            } | Where-Object { $_ })
        }
    }
    catch {
        $models = @()
    }
    $global:OsyncCompletionCache[$cacheKey] = @{ Time = Get-Date; Models = $models }
    return $models
}

# Register argument completer for osync (native executable)
Register-ArgumentCompleter -Native -CommandName osync -ScriptBlock {
    param($wordToComplete, $commandAst, $cursorPosition)

    $commands = @('cp', 'copy', 'ls', 'list', 'rm', 'remove', 'del', 'delete', 'update', 'show', 'run', 'chat', 'ps', 'load', 'unload')

    # Get all words in the command line
    $words = $commandAst.ToString() -split '\s+'

    # If we're completing the first argument (command)
    if ($words.Count -eq 1 -or ($words.Count -eq 2 -and $wordToComplete)) {
        $commands | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
            [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
        }
        return
    }

    # Get the command (first argument after osync)
    $command = $words[1]

    # Extract remote server URL if present (look for http:// or https://)
    $serverUrl = ""
    foreach ($word in $words) {
        if ($word -match '^https?://') {
            $serverUrl = $word
            break
        }
    }

    # Get models for completion (from local or remote server)
    $models = Get-OsyncModels -ServerUrl $serverUrl

    # Complete based on command
    switch ($command) {
        { $_ -in @('cp', 'copy') } {
            if ($wordToComplete -like '-*') {
                @('-bt', '-BufferSize', '-d') | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterName', $_)
                }
            }
            else {
                $models | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', "Model: $_")
                }
            }
        }

        { $_ -in @('ls', 'list') } {
            if ($wordToComplete -like '-*') {
                @('--size', '--sizeasc', '--time', '--timeasc', '-d') | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterName', $_)
                }
            }
            else {
                $models | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', "Model: $_")
                }
            }
        }

        { $_ -in @('rm', 'remove', 'del', 'delete') } {
            if ($wordToComplete -like '-*') {
                @('-d') | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterName', $_)
                }
            }
            else {
                $models | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', "Model: $_")
                }
            }
        }

        'update' {
            if ($wordToComplete -like '-*') {
                @('-d') | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterName', $_)
                }
            }
            else {
                $models | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', "Model: $_")
                }
            }
        }

        'show' {
            if ($wordToComplete -like '-*') {
                @('--license', '--modelfile', '--parameters', '--system', '--template', '-v', '--verbose', '-d') |
                    Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterName', $_)
                }
            }
            else {
                $models | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', "Model: $_")
                }
            }
        }

        { $_ -in @('run', 'chat') } {
            if ($wordToComplete -like '-*') {
                @('-d', '--verbose', '--no-wordwrap', '--format', '--keepalive', '--dimensions', '--think', '--hide-thinking', '--insecure', '--truncate') |
                    Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterName', $_)
                }
            }
            else {
                $models | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', "Model: $_")
                }
            }
        }

        'ps' {
            if ($wordToComplete -like '-*') {
                @('-d') | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterName', $_)
                }
            }
        }

        'load' {
            if ($wordToComplete -like '-*') {
                @('-d') | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterName', $_)
                }
            }
            else {
                $models | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', "Model: $_")
                }
            }
        }

        'unload' {
            if ($wordToComplete -like '-*') {
                @('-d') | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterName', $_)
                }
            }
            else {
                $models | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', "Model: $_")
                }
            }
        }

        default {
            # No completion
        }
    }
}

# osync PowerShell completion - END
""";
    }
}

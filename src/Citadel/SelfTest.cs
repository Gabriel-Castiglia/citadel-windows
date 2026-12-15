//
//  SelfTest.cs
//  Citadel: local AI chat for Windows.
//
//  Copyright (C) 2026 Gabriel Castiglia. Licensed under the GNU GPL, version 2 only.
//  Date: November 9, 2026
//  SPDX-License-Identifier: GPL-2.0-only
//
//  This program is free software: you can redistribute it and/or modify it under the terms of
//  the GNU General Public License, version 2, as published by the Free Software Foundation.
//  It is distributed WITHOUT ANY WARRANTY. See the LICENSE file for details.
//

using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace Citadel;

/// <summary>
/// End-to-end check driven through the same ChatModel the window uses:
///   Citadel.exe --self-test --memory-folder &lt;empty folder&gt; [--data-folder &lt;folder&gt;]
///   Citadel.exe --self-test --offline      (only the checks that need no Ollama)
/// Nothing is written to the conversations folder; memories go only to the given folder. The interface texts,
/// search, export, attachment and update checks run first, need no Ollama, and use made-up conversations in a
/// temporary folder.
/// </summary>
internal static class SelfTest
{
    private static int failures;

    private static void Say(string s)
    {
        Console.WriteLine(s);
        Console.Out.Flush();
    }

    private static void Check(bool ok, string what)
    {
        Say((ok ? "PASS  " : "FAIL  ") + what);
        if (!ok) failures++;
    }

    private static async Task<bool> WaitWhile(double seconds, Func<bool> busy)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (busy())
        {
            if (DateTime.UtcNow > until) return false;
            await Task.Delay(200);
        }
        return true;
    }

    public static async Task<bool> Run(ChatModel m, bool offline = false)
    {
        failures = 0;
        await OfflineChecks();
        if (offline)
        {
            Say(failures == 0 ? "ALL PASSED (offline)" : $"{failures} FAILED (offline)");
            return failures == 0;
        }
        if (Paths.MemoryOverride == null)
        {
            Say("FAIL  --self-test needs --memory-folder <temporary folder>");
            return false;
        }
        // Never write test memories into a folder the user really uses.
        string folder = Path.GetFullPath(MemoryStore.Folder).TrimEnd('\\');
        var inUse = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Citadel", "memories") };
        if (!string.IsNullOrEmpty(Settings.Current.MemoryFolder)) inUse.Add(Environment.ExpandEnvironmentVariables(Settings.Current.MemoryFolder));
        if (inUse.Any(f => string.Equals(Path.GetFullPath(f).TrimEnd('\\'), folder, StringComparison.OrdinalIgnoreCase)))
        {
            Say("FAIL  refusing to test against a memory folder in use: " + folder);
            return false;
        }
        Say("memory folder: " + folder);
        bool savedReason = Settings.Current.Reason;

        // Theme: twelve colours with their icons; light and dark give different colours; a change is announced.
        var (savedLook, savedAccent) = (Settings.Current.Appearance, Settings.Current.Accent);
        int loaded = 0;
        foreach (var acc in Theme.Accents) { try { if (Theme.AccentIcon(acc.Key).Width > 0) loaded++; } catch { } }
        Check(Theme.Accents.Length == 12 && loaded == 12, $"twelve theme colours, each with its icon ({loaded})");
        int changes = 0;
        void count() => changes++;
        Theme.Changed += count;
        Theme.SetAppearance("light");
        var lightWindow = ((SolidColorBrush)Theme.Window).Color;
        Theme.SetAppearance("dark");
        var darkWindow = ((SolidColorBrush)Theme.Window).Color;
        Theme.SetAccent("purple");
        Check(lightWindow.R > 200 && darkWindow.R < 60 && changes == 3, $"light and dark palettes, changes announced ({lightWindow} {darkWindow} {changes})");
        Check(((SolidColorBrush)Theme.Accent).Color == Color.FromRgb(0xB3, 0x92, 0xE0), "the accent takes the chosen colour");
        Theme.Changed -= count;
        Settings.Current.Appearance = savedLook; Settings.Current.Accent = savedAccent;

        await m.RefreshStatus();
        Check(m.Reachable == true, "Ollama reachable");
        Say("      models: " + string.Join(", ", m.Models));
        Check(m.Models.Contains(ChatModel.DefaultModel), $"default model {ChatModel.DefaultModel} installed");
        if (m.Models.Contains(ChatModel.DefaultModel)) Settings.Current.Model = ChatModel.DefaultModel;
        Check(ChatModel.SystemPrompt(new Conversation()).StartsWith("## How to answer (every reply)"), "system message starts with the rules file");

        // 1. Reason off
        Settings.Current.Reason = false;
        m.Composer = "What is 17 times 23? Reply with only the number.";
        m.Send();
        Check(m.IsGenerating, "stream started (Reason off)");
        await WaitWhile(300, () => m.IsGenerating);
        var a = m.Current?.Messages.LastOrDefault(x => x.Role == Role.Assistant);
        if (a != null)
        {
            Say("      answer: " + a.Content.Trim());
            Say($"      {a.Stats?.TokensPerSecond:0.0} tok/s, {a.Stats?.Seconds:0.0} s, thinking chars: {a.Thinking.Length}");
            Check(a.Content.Length > 0 && a.Thinking.Length == 0, "answer streamed with no thinking (Reason off)");
            Check(a.Content.Contains("391"), "answer is correct (391)");
        }
        else Check(false, "answer streamed (Reason off)");

        // 2. Reason on
        Settings.Current.Reason = true;
        m.Composer = "How many times does the letter r appear in the word strawberry? Reply with only the number.";
        m.Send();
        await WaitWhile(400, () => m.IsGenerating);
        a = m.Current?.Messages.LastOrDefault(x => x.Role == Role.Assistant);
        if (a != null)
        {
            Say("      answer: " + a.Content.Trim());
            Say($"      {a.Stats?.TokensPerSecond:0.0} tok/s, {a.Stats?.Seconds:0.0} s, thinking chars: {a.Thinking.Length}");
            Check(a.Thinking.Length > 0, "thinking streamed (Reason on)");
            Check(a.Content.Length > 0, "answer streamed after thinking (Reason on)");
        }
        else Check(false, "answer streamed (Reason on)");

        // 3. Stop closes the stream
        Settings.Current.Reason = false;
        m.Composer = "Write a long story of about 800 words about a lighthouse keeper.";
        m.Send();
        await Task.Delay(4000);
        m.Stop();
        bool stopped = await WaitWhile(15, () => m.IsGenerating);
        var last = m.Current?.Messages.LastOrDefault(x => x.Role == Role.Assistant);
        Check(stopped && last?.Stopped == true, $"Stop cancels the stream ({last?.Content.Length ?? 0} chars kept)");

        // 4. /save writes a memory and its index line
        MemoryDraft draft = null;
        void OnDraft(MemoryDraft d) => draft = d;
        m.DraftReady += OnDraft;
        m.Composer = "/save";
        m.Send();
        await WaitWhile(300, () => m.IsDraftingMemory);
        m.DraftReady -= OnDraft;
        if (draft != null)
        {
            Say("      draft file: " + draft.File);
            Say("      draft index line: " + draft.IndexLine);
            var lines = draft.Content.Split('\n');
            Check(lines.Length >= 2 && lines[0].StartsWith("# ") && lines[1].StartsWith("_Updated: ") && lines[1].Contains($"| Model: {m.SelectedModel}_"),
                  "memory starts with title and _Updated line");
            bool saved = m.ConfirmMemory(draft, out string error);
            string path = Path.Combine(MemoryStore.Folder, draft.File);
            byte[] raw = File.Exists(path) ? File.ReadAllBytes(path) : [];
            bool noBom = !(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
            Check(saved && raw.Length > 0 && noBom, $"memory file written (UTF-8, no BOM): {path} {error}");
            Check(MemoryStore.IndexText().Contains($"`{draft.File}` — "), "index line written in _index.md");
            Say("      _index.md: " + MemoryStore.IndexText().Trim());

            // 5. /mem loads it back
            m.NewConversation();
            m.Composer = "/mem " + draft.IndexLine;
            m.Send();
            var chip = m.Current?.Messages.LastOrDefault();
            Check(chip?.Role == Role.Memory && chip.MemoryFile == draft.File, $"/mem loads {draft.File}");
            Check(ChatModel.SystemPrompt(m.Current).Contains("### " + draft.File), "loaded memory is in the system message");
        }
        else Check(false, "/save produced a draft");
        m.Composer = "/mem zzzz qqqq";
        m.Send();
        Check(m.Current?.Messages.LastOrDefault()?.Role == Role.Notice, "/mem with no match says so");

        Settings.Current.Reason = savedReason;
        Say(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
        return failures == 0;
    }

    private static ChatMessage Msg(Role role, string content, DateTime date) => new() { Role = role, Content = content, Date = date };

    /// <summary>Interface texts, search, Markdown export, attachments and the pure parts of the updates. No Ollama, no network, no real data.</summary>
    private static async Task OfflineChecks()
    {
        InterfaceTextChecks();
        StreamAndFileChecks();
        string temp = Path.Combine(Path.GetTempPath(), "citadel-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        Say("temporary folder: " + temp);
        try
        {
            // Search: made-up conversations, saved and read back from a temporary data folder, never the real one.
            var day = new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
            var older = new Conversation { Title = "Trip", Created = day.AddDays(-2), Updated = day.AddDays(-2) };
            older.Messages.Add(Msg(Role.User, "When does the truck arrive?", day.AddDays(-2)));
            older.Messages.Add(Msg(Role.Assistant, "El Camión llegó a las nueve. Son dos\n  palabras juntas.", day.AddDays(-2)));
            var newer = new Conversation { Title = "Code", Created = day, Updated = day };
            newer.Messages.Add(Msg(Role.User, "Show PYTHON code, and the camion word once more.", day));
            newer.Messages.Add(Msg(Role.Assistant, "```python\nprint('hi')\n```", day));
            newer.Messages.Add(new ChatMessage { Role = Role.Notice, Content = "camion in a notice is not searched", Date = day });
            var echo = new Conversation { Title = "Echo", Created = day.AddDays(-5), Updated = day.AddDays(-5) };
            for (int i = 0; i < 8; i++) echo.Messages.Add(Msg(Role.User, $"eco {i}", day.AddDays(-5)));
            var longText = new Conversation { Title = "Long", Created = day.AddDays(-6), Updated = day.AddDays(-6) };
            longText.Messages.Add(Msg(Role.Assistant, string.Concat(Enumerable.Repeat("word ", 30)) + "needle " + string.Concat(Enumerable.Repeat("tail ", 40)), day.AddDays(-6)));

            string savedOverride = Paths.DataOverride;
            List<Conversation> loaded;
            try
            {
                Paths.DataOverride = Path.Combine(temp, "data");
                foreach (var c in new[] { older, newer, echo, longText }) ConversationStore.Save(c);
                loaded = ConversationStore.LoadAll();
            }
            finally { Paths.DataOverride = savedOverride; }
            Check(loaded.Count == 4 && loaded[0].Id == newer.Id, $"search: four test conversations saved and read back ({loaded.Count})");

            var hits = ConversationSearch.Find(loaded, "camion");
            Check(hits.Count == 2 && hits[0].Conversation.Id == newer.Id && hits[1].Match == "Camión",
                  $"search: no case or accents, newest first ({string.Join(" | ", hits.Select(h => h.Match))})");
            hits = ConversationSearch.Find(loaded, "  DOS palabras ");
            Check(hits.Count == 1 && hits[0].Match == "dos palabras" && hits[0].Before.EndsWith("Son ") && hits[0].After == " juntas.",
                  $"search: across a line break, with the text around it (\"{hits.FirstOrDefault()?.Before}[{hits.FirstOrDefault()?.Match}]{hits.FirstOrDefault()?.After}\")");
            hits = ConversationSearch.Find(loaded, "print('hi')");
            Check(hits.Count == 1 && hits[0].Message.Role == Role.Assistant, "search: inside an answer's code block");
            Check(ConversationSearch.Find(loaded, "eco").Count == 5, "search: at most five results per conversation");
            Check(ConversationSearch.Find(loaded, "zzqq").Count == 0 && ConversationSearch.Find(loaded, "a").Count == 0 && ConversationSearch.Find(loaded, "notice").Count == 0,
                  "search: nothing for no match, a single letter or a note from the app");
            hits = ConversationSearch.Find(loaded, "needle");
            Check(hits.Count == 1 && hits[0].Before.StartsWith("…word") && hits[0].After.EndsWith("tail…") && hits[0].Before.Length < 50,
                  $"search: a long message is cut around the match ({hits.FirstOrDefault()?.Before.Length} + {hits.FirstOrDefault()?.After.Length} chars)");

            // Export: one conversation with every kind of turn, compared with the expected Markdown.
            var conv = new Conversation { Title = "Sorting a list", Created = day, Updated = day.AddMinutes(5) };
            var question = Msg(Role.User, "How do I sort a list in Python?", day);
            question.Attachments.Add(new Attachment { Name = "notes.md", Text = "Use ```sorted```.\n" });
            conv.Messages.Add(question);
            conv.Messages.Add(new ChatMessage
            {
                Role = Role.Assistant, Thinking = "The user wants sorting.", Content = "Use `sorted()`:\n\n```python\nprint(sorted([3, 1, 2]))\n```",
                Stats = new AnswerStats { Model = "qwen3:8b", Tokens = 20, TokensPerSecond = 25.04, Seconds = 3.21 },
            });
            conv.Messages.Add(new ChatMessage { Role = Role.Memory, MemoryFile = "python.md", Content = "# Python\n" });
            conv.Messages.Add(new ChatMessage { Role = Role.Notice, Content = "Ollama is not reachable" });
            conv.Messages.Add(Msg(Role.User, "And in reverse?", day));
            conv.Messages.Add(new ChatMessage { Role = Role.Assistant, Content = "```python\nprint(sorted(x, reverse=True))", Stopped = true });
            const string expected =
                "# Sorting a list\n\n" +
                "- Date: 2026-11-20 09:00\n" +
                "- Last activity: 2026-11-20 09:05\n" +
                "- Model: qwen3:8b\n" +
                "- Exported with Citadel 1.3.0\n\n" +
                "## User\n\n" +
                "How do I sort a list in Python?\n\n" +
                "<details>\n<summary>Attachment: notes.md</summary>\n\n````text\nUse ```sorted```.\n````\n\n</details>\n\n" +
                "## Assistant\n\n" +
                "<details>\n<summary>Reasoning</summary>\n\n```text\nThe user wants sorting.\n```\n\n</details>\n\n" +
                "Use `sorted()`:\n\n```python\nprint(sorted([3, 1, 2]))\n```\n\n" +
                "_qwen3:8b · 25.0 tok/s · 3.2 s_\n\n" +
                "> Memory loaded: `python.md`\n\n" +
                "## User\n\n" +
                "And in reverse?\n\n" +
                "## Assistant\n\n" +
                "```python\nprint(sorted(x, reverse=True))\n```\n\n" +
                "_stopped_\n";
            string file = Path.Combine(temp, MarkdownExport.FileName(conv));
            Paths.WriteText(file, MarkdownExport.Render(conv, UiLanguage.En, TimeZoneInfo.Utc, "1.3.0"));
            byte[] raw = File.ReadAllBytes(file);
            string written = new System.Text.UTF8Encoding(false).GetString(raw);
            bool same = written == expected;
            if (!same)
            {
                int at = Enumerable.Range(0, Math.Min(written.Length, expected.Length)).FirstOrDefault(i => written[i] != expected[i], Math.Min(written.Length, expected.Length));
                Say("      first difference at " + at + ": " + written[Math.Max(0, at - 20)..Math.Min(written.Length, at + 40)].Replace("\n", "\\n"));
            }
            Check(same && raw[0] != 0xEF, $"export: the .md file is exactly the expected Markdown, UTF-8 without BOM ({Path.GetFileName(file)}, {raw.Length} bytes)");
            string es = MarkdownExport.Render(conv, UiLanguage.Es, TimeZoneInfo.Utc, "1.3.0");
            Check(es.Contains("\n## Usuario\n") && es.Contains("\n## Asistente\n") && es.Contains("- Fecha: 2026-11-20 09:00\n") && es.EndsWith("_detenida_\n"),
                  "export: Spanish headings and labels");
            string ja = MarkdownExport.Render(conv, UiLanguage.Ja, TimeZoneInfo.Utc, "1.3.0");
            Check(ja.Contains("\n## ユーザー\n") && ja.Contains("\n## アシスタント\n") && ja.Contains("- 日付: 2026-11-20 09:00\n") && ja.EndsWith("_停止_\n"),
                  "export: Japanese headings and labels");
            Check(MarkdownExport.FileName(new Conversation { Title = "a/b: c?" }) == "a-b- c.md" && MarkdownExport.FileName(new Conversation()) == "Citadel.md",
                  "export: file name without forbidden characters");
            Check(MarkdownExport.CloseFences("text\n```cs\nx\n```") == "text\n```cs\nx\n```" && MarkdownExport.CloseFences("```\nx") == "```\nx\n```",
                  "export: a code block left open is closed, a closed one is left alone");
            Check(MarkdownExport.FileName(new Conversation { Title = "con" }) == "Citadel - con.md" && MarkdownExport.FileName(new Conversation { Title = "Nul.txt" }) == "Citadel - Nul.txt.md",
                  "export: a name Windows reserves for a device gets a prefix");

            // Unicode: titles are never cut inside a surrogate pair, and folding survives a lone surrogate.
            string emojiTitle = Conversation.TitleFrom(new string('x', 59) + "\U0001F600 tail");
            Check(emojiTitle == new string('x', 59) + "…" && Text.Fold("A\uD83D") == "a\uD83D",
                  "unicode: a title is cut before an emoji, not inside it; a lone surrogate does not break the search");
            Check(ConversationSearch.Find(loaded, "eco", 5, 3).Count == 3, "search: the total limit is exact");

            // Updates: version comparison, SHA256SUMS.txt, the release answer and the check of the download.
            Check(MainWindow.IsNewer("v1.3.0", "1.2.0") && MainWindow.IsNewer("1.10.0", "1.9.0") && !MainWindow.IsNewer("v1.2.0", "1.2.0")
                  && !MainWindow.IsNewer("1.1.9", "1.2.0") && !MainWindow.IsNewer("latest", "1.2.0") && !MainWindow.IsNewer("", "1.2.0"),
                  "update: IsNewer compares versions, not text");
            string h1 = new('a', 64), h2 = new('B', 64), h3 = new('c', 64);
            string sums = $"{h1}  citadel-setup.exe\n{h2} *Citadel.exe\r\n{h3}  citadel.msi\nnot a line\n{new string('d', 63)}  short.exe\n";
            Check(MainWindow.HashFor(sums, "citadel-setup.exe") == h1 && MainWindow.HashFor(sums, "Citadel.exe") == h2.ToLowerInvariant()
                  && MainWindow.HashFor(sums, "CITADEL.MSI") == h3 && MainWindow.HashFor(sums, "short.exe") == null && MainWindow.HashFor(sums, "other.exe") == null,
                  "update: HashFor reads both SHA256SUMS.txt formats and ignores bad lines");
            var release = MainWindow.ParseRelease("""
                { "tag_name": "v1.3.0", "html_url": "https://github.com/Gabriel-Castiglia/citadel-windows/releases/tag/v1.3.0",
                  "assets": [
                    { "name": "citadel-setup.exe", "browser_download_url": "https://example.invalid/citadel-setup.exe" },
                    { "name": "citadel.msi", "browser_download_url": "https://example.invalid/citadel.msi" },
                    { "name": "Citadel.exe", "browser_download_url": "https://example.invalid/Citadel.exe" },
                    { "name": "SHA256SUMS.txt", "browser_download_url": "https://example.invalid/SHA256SUMS.txt" },
                    { "name": "release.sig", "browser_download_url": "https://example.invalid/release.sig" } ] }
                """);
            Check(release.Tag == "1.3.0" && release.SetupUrl.EndsWith("/citadel-setup.exe") && release.SumsUrl.EndsWith("/SHA256SUMS.txt") && release.Page.EndsWith("/v1.3.0")
                  && release.SigUrl.EndsWith("/release.sig") && release.SetupSigUrl == null,
                  "update: the release gives its version, page, setup, hashes and signature");
            var signedSetup = MainWindow.ParseRelease("""
                { "tag_name": "v1.4.1", "assets": [
                    { "name": "citadel-setup.exe.sig", "browser_download_url": "https://example.invalid/s.sig" },
                    { "name": "citadel-setup.exe", "browser_download_url": "https://example.invalid/citadel-setup.exe" } ] }
                """);
            Check(signedSetup.SetupSigUrl?.EndsWith("/s.sig") == true && signedSetup.SetupUrl.EndsWith("/citadel-setup.exe") && signedSetup.SumsUrl == null,
                  "update: a release from 1.4.1 on gives the setup program's own signature");
            // release.sig: real signatures by the author's two keys (the PC's, the Mac's) of the same bytes; any change is refused
            var signedSums = System.Text.Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef0123456789abcdef0123456789ABCDEF  Vigia-Setup-9.9.9.exe\n"
                                                                + "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff *Vigia_Manual_EN.pdf\n");
            const string pcSig = "rEEKYRSXLO7VKbID/El7ZkFBh1uKIPNS38KopNSZ6DEm7knfIUjxch9kmv8xfREc6bLKka+bePFZ1BKzO+15ww==";
            const string macSig = "K8+3h6FgPjn2ZyH3HsLWof4obfKfyW00p3YKE9WQFoEF+umfN6/OMxMQNrQbc3XqkKrZSz3QexCBIZEMrdrvKg==";
            var changedSums = (byte[])signedSums.Clone(); changedSums[0] ^= 1;
            Check(ReleaseSignature.Valid(signedSums, pcSig + "\n") && ReleaseSignature.Valid(signedSums, macSig)
                  && !ReleaseSignature.Valid(changedSums, pcSig) && !ReleaseSignature.Valid(changedSums, macSig)
                  && !ReleaseSignature.Valid(signedSums, "") && !ReleaseSignature.Valid(signedSums, null) && !ReleaseSignature.Valid(signedSums, "not base64!"),
                  "update: the release signature, either key, exactly those bytes");
            await HeldSetupChecks(temp, signedSums, pcSig, h1);
        }
        catch (Exception ex) { Check(false, "offline checks: " + ex); }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    /// <summary>
    /// The downloaded setup: kept only if its hash or the author's signature validates the bytes read from a handle
    /// that stays open; checked again right before it runs, so a file changed after its first check is refused and
    /// deleted; while held, it can be run but not written, renamed or deleted; each download in a new folder with a
    /// random name, and the setups of earlier updates deleted.
    /// </summary>
    private static async Task HeldSetupChecks(string temp, byte[] signed, string signature, string wrongHash)
    {
        static string Hash(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
        string download = Path.Combine(temp, "citadel-setup.exe");
        File.WriteAllText(download, "not really a setup");
        bool kept;
        await using (var held = await MainWindow.HoldVerified(download, null, Hash(File.ReadAllBytes(download)).ToUpperInvariant())) kept = held != null && File.Exists(download);
        bool deleted = await MainWindow.HoldVerified(download, null, wrongHash) == null && !File.Exists(download);
        Check(kept && deleted, "update: a download that matches its hash is kept; one that does not is deleted");

        // Valid when downloaded, changed while Citadel waits for an answer to finish: refused right before it runs.
        var changed = (byte[])signed.Clone();
        changed[^1] ^= 1;
        foreach (var (how, setupSignature, expected) in new[] { ("its signature", signature, (string)null), ("its hash", null, Hash(signed)) })
        {
            File.WriteAllBytes(download, signed);
            bool first;
            await using (var held = await MainWindow.HoldVerified(download, setupSignature, expected)) first = held != null;
            File.WriteAllBytes(download, changed);
            bool refused;
            await using (var held = await MainWindow.HoldVerified(download, setupSignature, expected)) refused = held == null && !File.Exists(download);
            Check(first && refused, $"update: a setup changed after the check of {how} is refused and deleted right before it runs");
        }

        // Held from that check until Citadel exits: others may read and run it, not write, rename or delete it.
        string exe = Path.Combine(temp, "held.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
        await using (var held = await MainWindow.HoldVerified(exe, null, Hash(File.ReadAllBytes(exe))))
        {
            bool cannotWrite = false, cannotDelete = false, cannotRename = false;
            try { using var w = new FileStream(exe, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); } catch (IOException) { cannotWrite = true; }
            try { File.Delete(exe); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { cannotDelete = true; }
            try { File.Move(exe, exe + ".moved"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { cannotRename = true; }
            Check(held != null && cannotWrite && cannotDelete && cannotRename && File.Exists(exe),
                  $"update: the checked setup is held: it cannot be written, deleted or renamed ({cannotWrite} {cannotDelete} {cannotRename})");
            int code = -1;
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "/c exit 7") { UseShellExecute = false, CreateNoWindow = true });
                if (p.WaitForExit(20000)) code = p.ExitCode;
            }
            catch (Exception ex) { Say("      error: " + ex.Message); }
            Check(code == 7, "update: a held setup can still be started");
        }

        // A new folder with a random name for each download; the leftovers of earlier ones are deleted.
        string a = MainWindow.NewUpdateDir(), b = MainWindow.NewUpdateDir();
        bool random = a != b && Directory.Exists(a) && Directory.Exists(b)
                      && new[] { a, b }.All(d => Path.GetFileName(d).StartsWith("CitadelUpdate-") && Path.GetFileName(d).Length > "CitadelUpdate-".Length
                                                 && string.Equals(Path.GetDirectoryName(d), Path.GetTempPath().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (random) { Directory.Delete(a); Directory.Delete(b); }
        Check(random, $"update: each download goes to a new folder with a random name ({Path.GetFileName(a)}, {Path.GetFileName(b)})");
        string fakeTemp = Path.Combine(temp, "temp"), old = Path.Combine(fakeTemp, "CitadelUpdate-x1y2z3"), legacy = Path.Combine(fakeTemp, "CitadelUpdate");
        foreach (string d in new[] { old, legacy, Path.Combine(fakeTemp, "Other") }) Directory.CreateDirectory(d);
        foreach (string f in new[] { Path.Combine(old, "citadel-setup.exe"), Path.Combine(legacy, "citadel-setup.exe"), Path.Combine(legacy, "draft.json") }) File.WriteAllText(f, "x");
        MainWindow.ForgetDownloads(fakeTemp);
        MainWindow.ForgetDownloads(Path.Combine(temp, "missing"));
        Check(!Directory.Exists(old) && !File.Exists(Path.Combine(legacy, "citadel-setup.exe")) && File.Exists(Path.Combine(legacy, "draft.json"))
              && Directory.Exists(Path.Combine(fakeTemp, "Other")),
              "update: the setups of earlier updates are deleted; the draft and other folders are left alone");
    }

    /// <summary>
    /// The three interface languages: every call to Loc.tr in the compiled program gives the Spanish, English and
    /// Japanese texts as literals, none of them empty, with the same markers in the three (format items such as
    /// {0}, line breaks, spaces at the ends, and the commands, keys, paths and files the text names).
    /// </summary>
    private static void InterfaceTextChecks()
    {
        Check(Loc.All.Length == 3 && Loc.All.All(l => Loc.FromCode(Loc.Code(l)) == l) && Loc.All.Select(Loc.NativeName).Distinct().Count() == 3
              && Loc.FromCode("JA") == UiLanguage.Ja && Loc.FromCode("fr") == UiLanguage.En && Loc.FromCode(null) == UiLanguage.En,
              "languages: English, Spanish and Japanese, each with its code and its name");
        var saved = Loc.Current;
        var names = new List<string>();
        foreach (var l in Loc.All) { Loc.Current = l; names.Add(Loc.tr("a", "b", "c") + Loc.tr("{0}-es", "{0}-en", "{0}-ja", 7)); }
        Loc.Current = saved;
        Check(names.SequenceEqual(["b7-en", "a7-es", "c7-ja"]), "languages: tr picks the text of the current language and fills its markers");

        var (calls, problems) = AuditTexts(typeof(Loc).Assembly);
        foreach (string p in problems.Take(20)) Say("      " + p);
        Check(calls >= 150 && problems.Count == 0, $"languages: {calls} interface texts, each with the same markers in Spanish, English and Japanese ({problems.Count} problems)");
    }

    /// <summary>Text markers that must be the same in the three languages.</summary>
    private static readonly Regex Marker = new(
        @"\{\d+(?:[,:][^}]*)?\}|(?<![\w.~/])/(?:mem|save)\b|%\w+%|\d+(?:\.\d+){2,}(?::\d+)?|\b[\w-]*\.(?:md|txt|exe)\b|\b(?:Ctrl|Shift)\+\w+|~/[\w./]+|ollama serve",
        RegexOptions.CultureInvariant);

    /// <summary>The markers of a text. Japanese needs no space after its full stop (。) before the next sentence,
    /// so there it counts as the space at the end when the other two languages have one.</summary>
    private static string Markers(string s, bool japanese = false)
    {
        var list = Marker.Matches(s).Select(m => m.Value).Order(StringComparer.Ordinal).ToList();
        list.Add("lines=" + s.Count(c => c == '\n'));
        list.Add("start=" + (s.Length > 0 && char.IsWhiteSpace(s[0])));
        list.Add("end=" + (s.Length > 0 && (char.IsWhiteSpace(s[^1]) || (japanese && s[^1] == '。'))));
        return string.Join(" | ", list);
    }

    /// <summary>Reads the code of every method and finds the calls to the two Loc.tr overloads with their literals.</summary>
    private static (int calls, List<string> problems) AuditTexts(Assembly assembly)
    {
        var one = new Dictionary<short, OpCode>();
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (f.GetValue(null) is OpCode op) one[op.Value] = op;
        var tr3 = typeof(Loc).GetMethod(nameof(Loc.tr), [typeof(string), typeof(string), typeof(string)]);
        var trN = typeof(Loc).GetMethod(nameof(Loc.tr), [typeof(string), typeof(string), typeof(string), typeof(object[])]);
        int calls = 0;
        var problems = new List<string>();
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var type in assembly.GetTypes().Where(t => t != typeof(Loc)))
        {
            foreach (var method in type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)))
            {
                byte[] il;
                try { il = method.GetMethodBody()?.GetILAsByteArray(); } catch { il = null; }
                if (il == null) continue;
                // Decode the instructions: opcode and, for ldstr and calls, the metadata token.
                var code = new List<(OpCode op, int token)>();
                for (int i = 0; i < il.Length;)
                {
                    short value = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
                    i += il[i] == 0xFE ? 2 : 1;
                    if (!one.TryGetValue(value, out var op)) { problems.Add($"{type.Name}.{method.Name}: unknown opcode {value:X}"); break; }
                    int token = 0, size = op.OperandType switch
                    {
                        OperandType.InlineNone => 0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                        OperandType.InlineVar => 2,
                        OperandType.InlineI8 or OperandType.InlineR => 8,
                        OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                        _ => 4,
                    };
                    if (size == 4) token = BitConverter.ToInt32(il, i);
                    code.Add((op, token));
                    i += size;
                }
                for (int k = 0; k < code.Count; k++)
                {
                    if (code[k].op != OpCodes.Call) continue;
                    MethodBase target;
                    try { target = method.Module.ResolveMethod(code[k].token, type.IsGenericType ? type.GetGenericArguments() : null, method.IsGenericMethod ? method.GetGenericArguments() : null); }
                    catch { continue; }
                    int first;
                    if (target == tr3) first = k - 3;
                    else if (target == trN)
                    {
                        // The three literals come right before the array of values: ldstr x3, ldc.i4, newarr.
                        first = -1;
                        for (int j = k - 5; j >= 0; j--)
                            if (code[j + 3].op.Name.StartsWith("ldc.i4") && code[j + 4].op == OpCodes.Newarr) { first = j; break; }
                    }
                    else continue;
                    calls++;
                    string where = $"{type.Name}.{method.Name}";
                    if (first < 0 || Enumerable.Range(first, 3).Any(j => code[j].op != OpCodes.Ldstr))
                    {
                        problems.Add(where + ": a call to tr without three literal texts");
                        continue;
                    }
                    string es = method.Module.ResolveString(code[first].token), en = method.Module.ResolveString(code[first + 1].token),
                           ja = method.Module.ResolveString(code[first + 2].token);
                    if (es.Length == 0 || en.Length == 0 || ja.Length == 0) problems.Add($"{where}: an empty text (\"{en}\")");
                    else if (Markers(es) != Markers(en) || Markers(ja, en.EndsWith(' ')) != Markers(en))
                        problems.Add($"{where}: different markers in \"{en}\": es [{Markers(es)}] en [{Markers(en)}] ja [{Markers(ja, en.EndsWith(' '))}]");
                }
            }
        }
        return (calls, problems);
    }

    /// <summary>The &lt;think&gt; tags split across pieces of the stream, and the encodings of attached files.</summary>
    private static void StreamAndFileChecks()
    {
        (string, string) Run(params string[] pieces)
        {
            var tags = new ThinkTags();
            string thinking = "", content = "";
            foreach (string p in pieces) { var (t, c) = tags.Feed(p); thinking += t; content += c; }
            var (rt, rc) = tags.Flush();
            return (thinking + rt, content + rc);
        }
        Check(Run("<think>plan</think>Hello") == ("plan", "Hello") && Run("<thi", "nk>pl", "an</th", "ink>Hel", "lo") == ("plan", "Hello")
              && Run("<", "think", ">a", "<", "/", "think", ">b") == ("a", "b"),
              "think tags: found whole or split across pieces of the stream");
        // deleting a memory leaves the index as Save writes it, even when it was edited by hand with CRLF line ends
        string memDir = Path.Combine(Path.GetTempPath(), "citadel-selftest-mem-" + Guid.NewGuid().ToString("N")[..8]);
        string savedOverride = Paths.MemoryOverride;
        try
        {
            Directory.CreateDirectory(memDir);
            Paths.MemoryOverride = memDir;
            File.WriteAllText(MemoryStore.IndexPath, "`a.md` — first\r\n`b.md` — second\r\n`c.md` — third");
            File.WriteAllText(Path.Combine(memDir, "b.md"), "b");
            MemoryStore.Delete("b.md");
            Check(File.ReadAllText(MemoryStore.IndexPath) == "`a.md` — first\n`c.md` — third\n" && !File.Exists(Path.Combine(memDir, "b.md")),
                  "memories: deleting one keeps the index tidy (LF line ends, a final one)");
        }
        finally
        {
            Paths.MemoryOverride = savedOverride;
            try { Directory.Delete(memDir, true); } catch { }
        }
        Check(Run("x < y and a <th") == ("", "x < y and a <th") && Run("<think>still thinking</thi") == ("still thinking</thi", "")
              && Run("no tags at all") == ("", "no tags at all"),
              "think tags: a partial tag left at the end is ordinary text");

        byte[] Bytes(System.Text.Encoding e, string s, bool bom) => [.. (bom ? e.GetPreamble() : []), .. e.GetBytes(s)];
        const string sample = "año, 日本語, ü";
        bool boms = TextFiles.Decode(Bytes(new System.Text.UTF8Encoding(true), sample, true)) == sample
                    && TextFiles.Decode(Bytes(System.Text.Encoding.Unicode, sample, true)) == sample
                    && TextFiles.Decode(Bytes(System.Text.Encoding.BigEndianUnicode, sample, true)) == sample
                    && TextFiles.Decode(Bytes(System.Text.Encoding.UTF32, sample, true)) == sample
                    && TextFiles.Decode(Bytes(new System.Text.UTF8Encoding(false), sample, false)) == sample;
        byte[] latin = [0x61, 0xF1, 0x6F, 0x20, 0xE9];   // "año é" in Windows-1252 / Latin-1: not valid UTF-8
        string ansi = TextFiles.Decode(latin);
        Check(boms && ansi == TextFiles.AnsiEncoding().GetString(latin) && TextFiles.Decode([]) == "",
              $"attachments: byte order marks, UTF-8 and the Windows ANSI code page ({TextFiles.AnsiEncoding().WebName}: \"{ansi}\")");
        Check(TextFiles.MaxBytes == 2 * 1024 * 1024, "attachments: at most 2 MB per file");
    }
}

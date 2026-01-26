using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SolutionBot
{
    internal sealed class SolutionConfig
    {
        public string DiscordToken { get; set; } = "";

        // New: list of blocked user IDs
        public List<ulong> BlockedUserIds { get; set; } = new();

        public Dictionary<string, SubjectConfig> Subjects { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class SubjectConfig
    {
        public AnswerConfig Answers { get; set; } = new();
    }

    internal static class SolutionConfigProvider
    {
        private static SolutionConfig? _cached;

        public static SolutionConfig Get()
        {
            if (_cached is not null) return _cached;

            var path = Path.Combine(AppContext.BaseDirectory, "config.json");
            if (!File.Exists(path))
                throw new FileNotFoundException("config.json not found.", path);

            var json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<SolutionConfig>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            }) ?? throw new InvalidDataException("Invalid JSON content.");

            if (string.IsNullOrWhiteSpace(cfg.DiscordToken))
                throw new InvalidDataException("discordToken is missing/empty in config.json.");

            if (cfg.Subjects is null || cfg.Subjects.Count == 0)
                throw new InvalidDataException("subjects is missing/empty in config.json.");

            // Normalize per-subject answer config
            foreach (var subject in cfg.Subjects)
            {
                if (subject.Value.Answers is null)
                    throw new InvalidDataException($"Subject '{subject.Key}' is missing 'answers'.");

                var answers = subject.Value.Answers;

                if (answers.Sources is null)
                    answers.Sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in answers.Sources)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value)) continue;
                    normalized[kv.Key.Trim()] = kv.Value.Trim();
                }
                answers.Sources = normalized;

                if (string.IsNullOrWhiteSpace(answers.DefaultSource))
                    throw new InvalidDataException($"Subject '{subject.Key}' is missing answers.defaultSource.");
                if (answers.Sources.Count == 0)
                    throw new InvalidDataException($"Subject '{subject.Key}' has empty answers.sources.");
                if (!answers.Sources.ContainsKey(answers.DefaultSource))
                    throw new InvalidDataException($"Subject '{subject.Key}': defaultSource '{answers.DefaultSource}' not found in answers.sources.");
            }

            _cached = cfg;
            return _cached;
        }
    }

    internal static class SubjectPaths
    {
        public static string BaseDataDir => Path.Combine(AppContext.BaseDirectory, "data");

        public static string SubjectDir(string subjectKey) =>
            Path.Combine(BaseDataDir, CacheService.Slugify(subjectKey));

        public static string GuildSubjectMapPath =>
            Path.Combine(BaseDataDir, "guild_subjects.json");

        public static string SchedulePath(string subjectKey) =>
            Path.Combine(SubjectDir(subjectKey), "schedule.json");
    }
}
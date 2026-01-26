using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace SolutionBot
{
    internal static class GuildSubjectStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static async Task<string?> GetSubjectAsync(ulong guildId)
        {
            var map = await LoadAsync();
            return map.TryGetValue(guildId.ToString(), out var subject) ? subject : null;
        }

        public static async Task SetSubjectAsync(ulong guildId, string subjectKey)
        {
            var map = await LoadAsync();
            map[guildId.ToString()] = subjectKey;

            Directory.CreateDirectory(Path.GetDirectoryName(SubjectPaths.GuildSubjectMapPath)!);

            var tmp = SubjectPaths.GuildSubjectMapPath + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(map, JsonOptions));

            if (File.Exists(SubjectPaths.GuildSubjectMapPath))
            {
                File.Replace(tmp, SubjectPaths.GuildSubjectMapPath, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tmp, SubjectPaths.GuildSubjectMapPath);
            }
        }

        private static async Task<Dictionary<string, string>> LoadAsync()
        {
            if (!File.Exists(SubjectPaths.GuildSubjectMapPath))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var json = await File.ReadAllTextAsync(SubjectPaths.GuildSubjectMapPath);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
                   ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
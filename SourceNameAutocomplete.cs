using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus.Entities;
using DSharpPlus.Commands.Processors.SlashCommands;
using DSharpPlus.Commands.Processors.SlashCommands.ArgumentModifiers;

namespace SolutionBot
{
    // Suggests up to 25 source names from the currently selected subject (config.json) while typing
    internal sealed class SourceNameAutoComplete : IAutoCompleteProvider
    {
        public ValueTask<IEnumerable<DiscordAutoCompleteChoice>> AutoCompleteAsync(AutoCompleteContext context)
        {
            SolutionConfig cfg;
            try
            {
                cfg = SolutionConfigProvider.Get();
            }
            catch
            {
                return ValueTask.FromResult<IEnumerable<DiscordAutoCompleteChoice>>(Array.Empty<DiscordAutoCompleteChoice>());
            }

            // Only meaningful in guilds (subject is stored per guild)
            if (context.Guild is null)
                return ValueTask.FromResult<IEnumerable<DiscordAutoCompleteChoice>>(Array.Empty<DiscordAutoCompleteChoice>());

            string? subjectKey;
            try
            {
                subjectKey = GuildSubjectStore.GetSubjectAsync(context.Guild.Id).GetAwaiter().GetResult();
            }
            catch
            {
                return ValueTask.FromResult<IEnumerable<DiscordAutoCompleteChoice>>(Array.Empty<DiscordAutoCompleteChoice>());
            }

            if (string.IsNullOrWhiteSpace(subjectKey) || !cfg.Subjects.TryGetValue(subjectKey, out var subjectCfg))
                return ValueTask.FromResult<IEnumerable<DiscordAutoCompleteChoice>>(Array.Empty<DiscordAutoCompleteChoice>());

            var answersCfg = subjectCfg.Answers;
            var query = context.UserInput?.Trim() ?? string.Empty;

            IEnumerable<string> names = answersCfg.Sources.Keys;
            if (!string.IsNullOrWhiteSpace(query))
                names = names.Where(n => n.Contains(query, StringComparison.OrdinalIgnoreCase));

            var ordered = names
                .OrderBy(n => n.Equals(answersCfg.DefaultSource, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Take(25)
                .Select(n => new DiscordAutoCompleteChoice(n, n));

            return ValueTask.FromResult<IEnumerable<DiscordAutoCompleteChoice>>(ordered);
        }
    }
}
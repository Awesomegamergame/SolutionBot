using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DSharpPlus.Commands.Processors.SlashCommands;
using DSharpPlus.Commands.Processors.SlashCommands.ArgumentModifiers;
using DSharpPlus.Entities;

namespace SolutionBot
{
    internal sealed class SubjectNameAutoComplete : IAutoCompleteProvider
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

            var query = context.UserInput?.Trim() ?? string.Empty;

            IEnumerable<string> subjects = cfg.Subjects.Keys;

            if (!string.IsNullOrWhiteSpace(query))
                subjects = subjects.Where(s => s.Contains(query, StringComparison.OrdinalIgnoreCase));

            var result = subjects
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .Take(25)
                .Select(s => new DiscordAutoCompleteChoice(s, s));

            return ValueTask.FromResult<IEnumerable<DiscordAutoCompleteChoice>>(result);
        }
    }
}
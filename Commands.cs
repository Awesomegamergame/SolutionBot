using DSharpPlus.Commands;
using DSharpPlus.Commands.Processors.SlashCommands.ArgumentModifiers;
using DSharpPlus.Commands.Processors.SlashCommands.Metadata;
using DSharpPlus.Entities;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SolutionBot
{
    public sealed class Commands
    {
        private readonly SolutionConfig _config;

        public Commands()
        {
            _config = SolutionConfigProvider.Get();
        }

        private bool IsBlocked(DiscordUser user)
            => _config.BlockedUserIds != null && _config.BlockedUserIds.Contains(user.Id);

        [Command("subject")]
        [Description("Set the subject for this server. This affects /answer and /schedule.")]
        [InteractionAllowedContexts(DiscordInteractionContextType.Guild)]
        public async Task SubjectAsync(
            CommandContext ctx,
            [Parameter("subject")]
            [SlashAutoCompleteProvider<SubjectNameAutoComplete>]
            [Description("Subject key from config.json")] string subject)
        {
            if (ctx.Guild is null)
            {
                await ctx.FollowupAsync(new DiscordInteractionResponseBuilder()
                    .WithContent("This command must be used in a server.")
                    .AsEphemeral(true));
                return;
            }

            await ctx.DeferResponseAsync();

            SolutionConfig rootCfg;
            try
            {
                rootCfg = SolutionConfigProvider.Get();
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Failed to load config.json: {ex.Message}"));
                return;
            }

            var key = (subject ?? "").Trim();
            if (!rootCfg.Subjects.ContainsKey(key))
            {
                var available = string.Join(", ", rootCfg.Subjects.Keys.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Unknown subject '{key}'. Available: {available}"));
                return;
            }

            await GuildSubjectStore.SetSubjectAsync(ctx.Guild.Id, key);

            Directory.CreateDirectory(SubjectPaths.SubjectDir(key));

            await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Subject for this server set to '{key}'."));
        }

        [Command("answer")]
        [Description("Find and send a JPG image of the page containing the given problem number (e.g., 2-10).")]
        [InteractionAllowedContexts(DiscordInteractionContextType.BotDM, DiscordInteractionContextType.Guild, DiscordInteractionContextType.PrivateChannel)]
        public async Task AnswerAsync(
            CommandContext ctx,
            [Parameter("problem")]
            [Description("Problem number, e.g., 2-10")] string problem,
            [Parameter("source")]
            [SlashAutoCompleteProvider<SourceNameAutoComplete>]
            [Description("Optional source name (depends on subject)")] string? source = null,
            [Parameter("subject")]
            [SlashAutoCompleteProvider<SubjectNameAutoComplete>]
            [Description("Optional subject key from config.json (required in DMs if not set by a server)")] string? subject = null)
        {
            if (IsBlocked(ctx.User))
                return;

            await ctx.DeferResponseAsync();

            SolutionConfig rootCfg;
            try
            {
                rootCfg = SolutionConfigProvider.Get();
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"Failed to load config.json: {ex.Message}"));
                return;
            }

            // Resolve subject: explicit parameter wins; else use guild setting; else error (DMs).
            var subjectKey = string.IsNullOrWhiteSpace(subject) ? null : subject.Trim();

            if (string.IsNullOrWhiteSpace(subjectKey) && ctx.Guild is not null)
                subjectKey = await GuildSubjectStore.GetSubjectAsync(ctx.Guild.Id);

            if (string.IsNullOrWhiteSpace(subjectKey))
            {
                var available = string.Join(", ", rootCfg.Subjects.Keys.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"No subject specified. In DMs, pass `/answer ... subject:<subject>`. Available: {available}"));
                return;
            }

            if (!rootCfg.Subjects.TryGetValue(subjectKey, out var subjectCfg))
            {
                var available = string.Join(", ", rootCfg.Subjects.Keys.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"Unknown subject '{subjectKey}'. Available: {available}"));
                return;
            }

            var answersCfg = subjectCfg.Answers;

            var sourceName = string.IsNullOrWhiteSpace(source) ? answersCfg.DefaultSource : source.Trim();
            if (!answersCfg.Sources.TryGetValue(sourceName, out var pdfPath) || string.IsNullOrWhiteSpace(pdfPath))
            {
                var available = string.Join(", ", answersCfg.Sources.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"Unknown source '{sourceName}' for subject '{subjectKey}'. Available: {available}"));
                return;
            }

            if (!File.Exists(pdfPath))
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"PDF not found for '{subjectKey}/{sourceName}' at: {pdfPath}"));
                return;
            }

            var normalized = NormalizeProblem(problem);
            if (normalized is null)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent("Invalid problem format. Use something like 2-10 or 5.10."));
                return;
            }

            var srcSlug = Path.GetFileNameWithoutExtension(pdfPath) ?? CacheService.Slugify(sourceName);

            // Read-only cache: <pdf dir>/<pdf name without extension>/<problem>.jpg
            var cachedPath = CacheService.GetCachedImagePath(pdfPath, normalized);
            if (File.Exists(cachedPath))
            {
                try
                {
                    await using var cfs = File.OpenRead(cachedPath);

                    var webhook = new DiscordWebhookBuilder()
                        .WithContent($"Answer page for {normalized} from '{subjectKey}/{sourceName}' (prebuilt cache).")
                        .AddFile($"answer-{normalized}-{srcSlug}.jpg", cfs);

                    await ctx.EditResponseAsync(webhook);
                }
                catch (Exception ex)
                {
                    await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                        .WithContent($"Failed to send cached image: {ex.Message}"));
                }

                return;
            }

            // Cache miss: search the PDF and render the matching page on demand.
            int? foundPage;
            try
            {
                foundPage = await Task.Run(() => PdfHelpers.FindFirstMatchingPage(pdfPath, normalized));
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"Cache miss, and PDF search failed: {ex.Message}"));
                return;
            }

            if (foundPage is null)
            {
                var expectedDir = CacheService.GetCacheDir(pdfPath);
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent(
                        $"No prebuilt cache file found for `{normalized}`, and the problem was not found in the PDF text.\n" +
                        $"Expected cache: `{cachedPath}`\n" +
                        $"Cache folder: `{expectedDir}`"));
                return;
            }

            string tempJpeg;
            try
            {
                // Use higher quality for on-demand renders.
                tempJpeg = await Task.Run(() => PdfHelpers.RenderPageToJpeg(pdfPath, foundPage.Value, dpi: 300, jpegQuality: 95));
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"Found `{normalized}` on page {foundPage.Value}, but rendering failed: {ex.Message}"));
                return;
            }

            try
            {
                await using var fs = File.OpenRead(tempJpeg);

                var webhook = new DiscordWebhookBuilder()
                    .WithContent($"Answer page for {normalized} from '{subjectKey}/{sourceName}' (searched PDF, page {foundPage.Value}).")
                    .AddFile($"answer-{normalized}-{srcSlug}.jpg", fs);

                await ctx.EditResponseAsync(webhook);
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"Failed to send rendered image: {ex.Message}"));
            }
            finally
            {
                try { if (File.Exists(tempJpeg)) File.Delete(tempJpeg); } catch { /* ignore */ }
            }
        }

        private static string? NormalizeProblem(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            var trimmed = input.Trim();
            var m = Regex.Match(trimmed, "^\\s*(\\d+)\\s*[\\p{Pd}\\.]+\\s*(\\d+)\\s*$");
            if (!m.Success) return null;
            return $"{m.Groups[1].Value}-{m.Groups[2].Value}";
        }

        // Schedule commands unchanged for now; next step is making ScheduleService subject-based too.
        // (I can patch that next in the same style.)
        [Command("schedule")]
        [InteractionAllowedContexts(DiscordInteractionContextType.Guild)]
        [Description("Show upcoming tests, quizzes, and mastering items.")]
        public async Task ScheduleListAsync(
            CommandContext ctx,
            [Parameter("includePast")]
            [Description("Include past dates as well")] bool includePast = false)
        {
            await ctx.DeferResponseAsync();

            SolutionConfig rootCfg;
            try
            {
                rootCfg = SolutionConfigProvider.Get();
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Failed to load config.json: {ex.Message}"));
                return;
            }

            var subjectKey = await GuildSubjectStore.GetSubjectAsync(ctx.Guild!.Id);
            if (string.IsNullOrWhiteSpace(subjectKey) || !rootCfg.Subjects.ContainsKey(subjectKey))
            {
                var available = string.Join(", ", rootCfg.Subjects.Keys.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"No subject is set for this server. Run `/subject <subject>` first. Available: {available}"));
                return;
            }

            try
            {
                var (embed, components) = await ScheduleService.BuildPageAsync(subjectKey, includePast, 0, ctx.User.Id);

                var builder = new DiscordWebhookBuilder().AddEmbed(embed);
                if (components.Length > 0) builder.AddActionRowComponent(components);

                await ctx.EditResponseAsync(builder);
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Failed to build schedule: {ex.Message}"));
            }
        }

        [Command("schedule-add")]
        [InteractionAllowedContexts(DiscordInteractionContextType.Guild)]
        [Description("Add a test/quiz/mastering item to the schedule.")]
        public async Task ScheduleAddAsync(
            CommandContext ctx,
            [Parameter("kind")]
            [Description("Type of item")]
            [SlashChoiceProvider<ScheduleKindChoiceProvider>] string kind,
            [Parameter("title")]
            [Description("Short title or subject")] string title,
            [Parameter("date")]
            [Description("Date (YYYY-MM-DD)")] string date,
            [Parameter("description")]
            [Description("Optional description of topics")] string? description = null)
        {
            // Prevent use in direct messages
            if (ctx.Guild is null)
            {
                await ctx.FollowupAsync(
                    new DiscordInteractionResponseBuilder().WithContent("The /schedule-add command cannot be used in direct messages. Please run this command in a server channel."));
                return;
            }

            await ctx.DeferResponseAsync();

            if (!DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("Invalid date. Use YYYY-MM-DD (e.g., 2025-11-03)."));
                return;
            }

            SolutionConfig rootCfg;
            try { rootCfg = SolutionConfigProvider.Get(); }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Failed to load config.json: {ex.Message}"));
                return;
            }

            var subjectKey = await GuildSubjectStore.GetSubjectAsync(ctx.Guild.Id);
            if (string.IsNullOrWhiteSpace(subjectKey) || !rootCfg.Subjects.ContainsKey(subjectKey))
            {
                var available = string.Join(", ", rootCfg.Subjects.Keys.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"No subject is set for this server. Run `/subject <subject>` first. Available: {available}"));
                return;
            }

            List<ScheduleService.ScheduleItem> items;
            try
            {
                items = await ScheduleService.LoadAsync(subjectKey);
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Failed to read schedule.json: {ex.Message}"));
                return;
            }

            var kindNormalized = kind?.Trim().ToLowerInvariant();
            var storedKind = kindNormalized switch
            {
                "quiz" => "quiz",
                "mastering" => "mastering",
                _ => "test"
            };

            var item = new ScheduleService.ScheduleItem
            {
                Id = ScheduleService.NewId(),
                Kind = storedKind,
                Title = title?.Trim() ?? "",
                Date = d,
                Description = string.IsNullOrWhiteSpace(description) ? null : description!.Trim()
            };

            items.Add(item);

            try
            {
                await ScheduleService.SaveAsync(subjectKey, items);
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Failed to save schedule.json: {ex.Message}"));
                return;
            }

            var kindTitle = item.Kind switch
            {
                "quiz" => "Quiz",
                "mastering" => "Mastering",
                _ => "Test"
            };

            await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                .WithContent($"Added [{kindTitle}] {item.Date:MM/dd/yyyy} - {item.Title} (id: {item.Id})"));
        }

        [Command("schedule-remove")]
        [InteractionAllowedContexts(DiscordInteractionContextType.Guild)]
        [Description("Remove a scheduled item by id or list index.")]
        public async Task ScheduleRemoveAsync(
            CommandContext ctx,
            [Parameter("idOrIndex")]
            [Description("The id shown in /schedule, or the number from the list")] string idOrIndex)
        {
            // Prevent use in direct messages
            if (ctx.Guild is null)
            {
                await ctx.FollowupAsync(
                    new DiscordInteractionResponseBuilder().WithContent("The /schedule-remove command cannot be used in direct messages. Please run this command in a server channel."));
                return;
            }

            await ctx.DeferResponseAsync();

            SolutionConfig rootCfg;
            try { rootCfg = SolutionConfigProvider.Get(); }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Failed to load config.json: {ex.Message}"));
                return;
            }

            var subjectKey = await GuildSubjectStore.GetSubjectAsync(ctx.Guild.Id);
            if (string.IsNullOrWhiteSpace(subjectKey) || !rootCfg.Subjects.ContainsKey(subjectKey))
            {
                var available = string.Join(", ", rootCfg.Subjects.Keys.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                    .WithContent($"No subject is set for this server. Run `/subject <subject>` first. Available: {available}"));
                return;
            }

            List<ScheduleService.ScheduleItem> items;
            try
            {
                items = await ScheduleService.LoadAsync(subjectKey);
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Failed to read schedule.json: {ex.Message}"));
                return;
            }

            if (items.Count == 0)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("Schedule is empty."));
                return;
            }

            ScheduleService.ScheduleItem? toRemove = null;

            if (int.TryParse(idOrIndex.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
            {
                var ordered = items.OrderBy(i => i.Date).ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase).ToList();
                if (idx >= 1 && idx <= ordered.Count)
                    toRemove = ordered[idx - 1];
            }

            if (toRemove is null)
            {
                var key = idOrIndex.Trim();
                toRemove = items.FirstOrDefault(i => i.Id.Equals(key, StringComparison.OrdinalIgnoreCase));
            }

            if (toRemove is null)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent("No matching item found with that id or index."));
                return;
            }

            items.RemoveAll(i => i.Id.Equals(toRemove.Id, StringComparison.OrdinalIgnoreCase));

            try
            {
                await ScheduleService.SaveAsync(subjectKey, items);
            }
            catch (Exception ex)
            {
                await ctx.EditResponseAsync(new DiscordWebhookBuilder().WithContent($"Failed to save schedule.json: {ex.Message}"));
                return;
            }

            var kindTitle = toRemove.Kind switch
            {
                "quiz" => "Quiz",
                "mastering" => "Mastering",
                _ => "Test"
            };
            await ctx.EditResponseAsync(new DiscordWebhookBuilder()
                .WithContent($"Removed [{kindTitle}] {toRemove.Date:MM/dd/yyyy} - {toRemove.Title} (id: {toRemove.Id})"));
        }
    }
}
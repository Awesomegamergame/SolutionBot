using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;

namespace SolutionBot
{
    internal static class ScheduleService
    {
        private const int PageSize = 3;

        private static readonly JsonSerializerOptions ScheduleJsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static string GetSchedulePath(string subjectKey) => SubjectPaths.SchedulePath(subjectKey);

        internal sealed class ScheduleItem
        {
            public string Id { get; set; } = NewId();
            public string Kind { get; set; } = "test";
            public string Title { get; set; } = "";
            public DateOnly Date { get; set; }
            public string? Description { get; set; }
        }

        public static void WireUp(DiscordClientBuilder builder)
        {
            builder.ConfigureEventHandlers(
                (configure) =>
                {
                    configure.HandleComponentInteractionCreated(HandlePaginationAsync);
                }
            );
        }

        private static async Task HandlePaginationAsync(DiscordClient sender, ComponentInteractionCreatedEventArgs e)
        {
            var id = e.Id;
            if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("schedule|", StringComparison.Ordinal))
                return;

            try
            {
                // schedule|<subject>|<action>|<includePast>|<page>|<ownerId>
                var parts = id.Split('|');
                if (parts.Length != 6) return;

                var subjectKey = parts[1];
                var action = parts[2];
                var includePast = parts[3] == "1";

                if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var page))
                    return;

                if (!ulong.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var ownerId))
                    return;

                if (e.User.Id != ownerId)
                {
                    await e.Interaction.CreateResponseAsync(
                        DiscordInteractionResponseType.ChannelMessageWithSource,
                        new DiscordInteractionResponseBuilder()
                            .WithContent("Only the original requester can use these buttons.")
                            .AsEphemeral(true));
                    return;
                }

                var newPage = action.Equals("next", StringComparison.OrdinalIgnoreCase) ? page + 1 :
                              action.Equals("back", StringComparison.OrdinalIgnoreCase) ? page - 1 : page;

                var (embed, components) = await BuildPageAsync(subjectKey, includePast, newPage, ownerId);

                var resp = new DiscordInteractionResponseBuilder().AddEmbed(embed);
                if (components.Length > 0)
                {
                    resp.AddActionRowComponent(components);
                }
                else
                {
                    // Replace any existing buttons with disabled nav to avoid stale interactions
                    var disabledBack = new DiscordButtonComponent(
                        DiscordButtonStyle.Secondary,
                        $"schedule|{subjectKey}|noop|0|0|{ownerId}",
                        "Back",
                        true);

                    var disabledNext = new DiscordButtonComponent(
                        DiscordButtonStyle.Primary,
                        $"schedule|{subjectKey}|noop|0|0|{ownerId}",
                        "Next",
                        true);

                    resp.AddActionRowComponent(disabledBack, disabledNext);
                }

                await e.Interaction.CreateResponseAsync(DiscordInteractionResponseType.UpdateMessage, resp);
            }
            catch (Exception ex)
            {
                await e.Interaction.CreateResponseAsync(
                    DiscordInteractionResponseType.ChannelMessageWithSource,
                    new DiscordInteractionResponseBuilder()
                        .WithContent($"Failed to update schedule: {ex.Message}")
                        .AsEphemeral(true));
            }
        }

        internal static async Task<(DiscordEmbed Embed, DiscordButtonComponent[] Components)> BuildPageAsync(string subjectKey, bool includePast, int pageIndex, ulong userId)
        {
            var items = await LoadAsync(subjectKey);

            var today = DateOnly.FromDateTime(DateTime.Now);
            var filtered = items
                .Where(i => includePast || i.Date >= today)
                .OrderBy(i => i.Date)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var total = filtered.Count;
            if (total == 0)
            {
                var emptyEmbed = new DiscordEmbedBuilder()
                    .WithTitle(includePast ? "Schedule" : "Upcoming Schedule")
                    .WithDescription(includePast ? "No scheduled items." : "No upcoming items.")
                    .WithColor(new DiscordColor(0x5865F2))
                    .WithTimestamp(DateTimeOffset.Now)
                    .Build();

                return (emptyEmbed, Array.Empty<DiscordButtonComponent>());
            }

            var totalPages = (int)Math.Ceiling(total / (double)PageSize);
            pageIndex = Math.Clamp(pageIndex, 0, Math.Max(0, totalPages - 1));

            var start = pageIndex * PageSize;
            var page = filtered.Skip(start).Take(PageSize).ToList();

            var embedBuilder = new DiscordEmbedBuilder()
                .WithTitle(includePast ? "Schedule" : "Upcoming Schedule")
                .WithDescription($"Showing {start + 1}�{start + page.Count} of {total} {(includePast ? "total" : "upcoming")} item(s). Page {pageIndex + 1}/{totalPages}.")
                .WithColor(new DiscordColor(0x5865F2))
                .WithFooter("Use /schedule-add to add items, /schedule-remove <id or index> to remove.", null)
                .WithTimestamp(DateTimeOffset.Now);

            for (int i = 0; i < page.Count; i++)
            {
                var it = page[i];
                var absoluteIndex = start + i + 1;
                var dateStr = it.Date.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);

                var kind = it.Kind switch
                {
                    "quiz" => "Quiz",
                    "mastering" => "Mastering",
                    _ => "Test"
                };

                var title = string.IsNullOrWhiteSpace(it.Title) ? "(no title)" : it.Title.Trim();

                var fieldName = $"{absoluteIndex}. {dateStr} � {kind}: {Truncate(title, 110)}";
                if (fieldName.Length > 256) fieldName = Truncate(fieldName, 256);

                var value = string.IsNullOrWhiteSpace(it.Description)
                    ? $"id: `{it.Id}`"
                    : $"{Truncate(it.Description!.Trim(), 900)}\n id: `{it.Id}`";

                embedBuilder.AddField(fieldName, value, inline: false);
            }

            var isFirst = pageIndex <= 0;
            var isLast = pageIndex >= totalPages - 1;

            var backId = $"schedule|{subjectKey}|back|{(includePast ? "1" : "0")}|{pageIndex}|{userId}";
            var nextId = $"schedule|{subjectKey}|next|{(includePast ? "1" : "0")}|{pageIndex}|{userId}";

            var backBtn = new DiscordButtonComponent(DiscordButtonStyle.Secondary, backId, "Back", isFirst);
            var nextBtn = new DiscordButtonComponent(DiscordButtonStyle.Primary, nextId, "Next", isLast);

            return (embedBuilder.Build(), new DiscordButtonComponent[] { backBtn, nextBtn });
        }

        internal static async Task<List<ScheduleItem>> LoadAsync(string subjectKey)
        {
            var path = GetSchedulePath(subjectKey);

            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, "[]");
                return new List<ScheduleItem>();
            }

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var items = await JsonSerializer.DeserializeAsync<List<ScheduleItem>>(fs, ScheduleJsonOptions);
            return items ?? new List<ScheduleItem>();
        }

        internal static async Task SaveAsync(string subjectKey, List<ScheduleItem> items)
        {
            var path = GetSchedulePath(subjectKey);

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var tmp = path + ".tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(fs, items, ScheduleJsonOptions);
                await fs.FlushAsync();
            }

            if (File.Exists(path))
            {
                try
                {
                    var backup = path + ".bak";
                    File.Replace(tmp, path, backup, ignoreMetadataErrors: true);
                    try { File.Delete(backup); } catch { }
                }
                catch
                {
                    File.Copy(tmp, path, overwrite: true);
                }
                finally
                {
                    try { File.Delete(tmp); } catch { }
                }

                return;
            }

            File.Move(tmp, path);
        }

        internal static string NewId()
        {
            Span<byte> buf = stackalloc byte[4];
            RandomNumberGenerator.Fill(buf);
            return Convert.ToHexString(buf).ToLowerInvariant();
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.Length <= max ? s : s.Substring(0, Math.Max(0, max - 1)) + "�";
        }
    }
}
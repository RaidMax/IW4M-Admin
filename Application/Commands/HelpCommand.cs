using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Data.Models.Client;
using SharedLibraryCore;
using SharedLibraryCore.Commands;
using SharedLibraryCore.Configuration;
using SharedLibraryCore.Interfaces;

namespace IW4MAdmin.Application.Commands
{
    /// <summary>
    /// Shows the categories that there are commands for, the commands of one category, or how to use one command
    /// </summary>
    public class HelpCommand : Command
    {
        private const int LineLength = 90;
        private const int LinesPerPage = 3;

        // the most common first, and those of plugins before the rest
        private static readonly string[] CategoryOrder =
        [
            CommandCategories.Info, CommandCategories.Chat, CommandCategories.Ranks, CommandCategories.Players, CommandCategories.Punish,
            CommandCategories.Server, CommandCategories.Fun, CommandCategories.Zombies, CommandCategories.Manage
        ];

        public HelpCommand(CommandConfiguration config, ITranslationLookup translationLookup) :
            base(config, translationLookup)
        {
            Name = "help";
            Description = translationLookup["COMMANDS_HELP_DESC"];
            Alias = "h";
            Category = CommandCategories.Info;
            Permission = EFClient.Permission.User;
            RequiresTarget = false;
            Arguments = new[]
            {
                new CommandArgument
                {
                    Name = translationLookup["COMMANDS_ARGS_COMMANDS"],
                    Required = false
                }
            };
        }

        public override async Task ExecuteAsync(GameEvent gameEvent)
        {
            var commands = gameEvent.Owner.Manager.Commands.Distinct().Where(command =>
                    command.SupportedGames == null || !command.SupportedGames.Any() ||
                    command.SupportedGames.Contains(gameEvent.Owner.GameName))
                .Where(command => gameEvent.Origin.Level >= command.Permission)
                .ToList();

            await gameEvent.Origin.TellAsync(GetHelp(gameEvent.Data ?? "", commands));
        }

        /// <summary>What to answer</summary>
        /// <param name="request">nothing, a category with or without a page, or a command</param>
        /// <param name="commands">those that the player can use here</param>
        public IReadOnlyList<string> GetHelp(string request, IReadOnlyCollection<IManagerCommand> commands)
        {
            var prefix = _config?.CommandPrefix ?? "!";
            var words = request.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var categories = commands.GroupBy(CategoryOf, StringComparer.OrdinalIgnoreCase)
                .OrderBy(category => Array.IndexOf(CategoryOrder, category.Key) is var index and >= 0 ? index : CategoryOrder.Length)
                .ThenBy(category => category.Key == CommandCategories.Other)
                .ThenBy(category => category.Key)
                .ToList();

            if (words.Length == 0)
            {
                return
                [
                    .. Lines(categories.Select(category => NameOf(category.Key)),
                        Text("COMMANDS_HELP_CATEGORIES", "Commands by category:") + " "),
                    Text("COMMANDS_HELP_CATEGORIES_HINT",
                            "Type (Color::Yellow){{prefix}}{{help}} <category>(Color::White) for its commands, or (Color::Yellow){{prefix}}{{help}} <command>(Color::White) for how to use one")
                        .FormatExt(prefix, Name)
                ];
            }

            // with the prefix it can only be a command
            var isCommand = words[0].StartsWith(prefix) && words[0].Length > prefix.Length;
            var search = isCommand ? words[0][prefix.Length..] : words[0];

            if (!isCommand && categories.FirstOrDefault(category => Same(category.Key, search) || Same(NameOf(category.Key), search)) is
                    { } wanted)
            {
                return GetPage(wanted.Key, wanted, words.Length > 1 && int.TryParse(words[1], out var page) ? page : 1, prefix);
            }

            if (commands.FirstOrDefault(command => Same(command.Name, search) || Same(command.Alias, search)) is { } match)
            {
                return
                [
                    $"(Color::Yellow){prefix}{match.Name}(Color::White) ({prefix}{match.Alias}): {match.Description}",
                    match.Syntax
                ];
            }

            var similar = commands.Where(command => Has(command.Name, search)).OrderBy(command => command.Name)
                .Concat(commands.Where(command => search.Length > 2 && Has(command.Description, search))
                    .OrderBy(command => command.Name))
                .Distinct()
                .Select(command => command.Name)
                .ToList();

            return similar.Count == 0
                ? [_translationLookup["COMMANDS_HELP_NOTFOUND"]]
                : Lines(similar, Text("COMMANDS_HELP_SIMILAR", "Did you mean:") + " ").Take(LinesPerPage).ToList();
        }

        private List<string> GetPage(string category, IEnumerable<IManagerCommand> commands, int page, string prefix)
        {
            var lines = Lines(commands.Select(command => command.Name).Order(), "");
            var pages = (lines.Count + LinesPerPage - 1) / LinesPerPage;
            page = Math.Clamp(page, 1, pages);
            var header = $"(Color::Yellow){NameOf(category)}(Color::White)";

            if (pages > 1)
            {
                header += $" {page}/{pages}";
            }

            if (page < pages)
            {
                header += " - " + Text("COMMANDS_HELP_NEXT_PAGE", "more with (Color::Yellow){{command}}(Color::White)")
                    .FormatExt($"{prefix}{Name} {NameOf(category)} {page + 1}");
            }

            return [header, .. lines.Skip((page - 1) * LinesPerPage).Take(LinesPerPage)];
        }

        /// <summary>As many names on a line as can be read in a game's chat</summary>
        private static List<string> Lines(IEnumerable<string> names, string start)
        {
            var lines = new List<string>();
            var line = start;
            var isEmpty = true;

            foreach (var name in names)
            {
                if (!isEmpty && line.Length + 2 + name.Length > LineLength)
                {
                    lines.Add(line);
                    line = "";
                    isEmpty = true;
                }

                line += isEmpty ? name : $", {name}";
                isEmpty = false;
            }

            lines.Add(line);
            return lines;
        }

        private static string CategoryOf(IManagerCommand command) =>
            string.IsNullOrWhiteSpace(command.Category) ? CommandCategories.Other : command.Category;

        private string NameOf(string category) => Text($"COMMANDS_HELP_CATEGORY_{category.ToUpperInvariant()}", category.ToLowerInvariant());

        /// <summary>English for texts that the translations do not have yet</summary>
        private string Text(string key, string english) =>
            _translationLookup[key] is { Length: > 0 } text && text != key ? text : english;

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static bool Has(string text, string part) =>
            text?.Contains(part, StringComparison.OrdinalIgnoreCase) is true;
    }
}

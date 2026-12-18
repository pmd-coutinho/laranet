// Shared with LaraNet.Generators (netstandard2.0): the generator parses command signatures at build time with this
// file, and the runtime parses closure commands' signatures with it. Keep it free of APIs newer than netstandard2.0.
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// The generator compiles this file into its own namespace, so its copy never clashes with LaraNet.Core's.
#if LARANET_GENERATORS
namespace LaraNet.Generators.Console.Signatures
#else
namespace LaraNet.Core.Cli
#endif
{
    /// <summary>A signature that Laravel (Symfony's input definition) would reject, with Laravel's message.</summary>
    public sealed class SignatureException : Exception
    {
        public SignatureException(string message) : base(message) { }
    }

    /// <summary>One argument of a command: <c>{user}</c>, <c>{user?}</c>, <c>{user=default}</c>, <c>{users*}</c>, <c>{users?*}</c>.</summary>
    public sealed class CommandArgument
    {
        public CommandArgument(string name, bool required, bool isArray, string? defaultValue, IReadOnlyList<string>? defaultValues, string description)
        {
            Name = name;
            Required = required;
            IsArray = isArray;
            Default = defaultValue;
            Defaults = defaultValues ?? (isArray ? Array.Empty<string>() : null);
            Description = description;
        }

        public string Name { get; }
        public bool Required { get; }
        public bool IsArray { get; }

        /// <summary>The default of a single-value argument, or null.</summary>
        public string? Default { get; }

        /// <summary>The default of an array argument (empty when none), or null for a single-value argument.</summary>
        public IReadOnlyList<string>? Defaults { get; }

        public string Description { get; }
    }

    /// <summary>
    /// One option of a command: <c>{--force}</c> (a flag), <c>{--queue=}</c> (an optional value), <c>{--queue=default}</c>,
    /// <c>{--id=*}</c> (a list), and a shortcut with <c>{--Q|queue}</c>.
    /// </summary>
    public sealed class CommandOption
    {
        public CommandOption(string name, string? shortcut, bool acceptsValue, bool valueRequired, bool isArray, string? defaultValue, IReadOnlyList<string>? defaultValues, string description)
        {
            Name = name;
            Shortcut = shortcut;
            AcceptsValue = acceptsValue;
            ValueRequired = valueRequired;
            IsArray = isArray;
            Default = defaultValue;
            Defaults = defaultValues ?? (isArray ? Array.Empty<string>() : null);
            Description = description;
        }

        public string Name { get; }

        /// <summary>The shortcut letters, several joined with <c>|</c>, or null.</summary>
        public string? Shortcut { get; }

        /// <summary>False for a flag (<c>{--force}</c>): its value is true when given and false otherwise.</summary>
        public bool AcceptsValue { get; }

        /// <summary>True when the option needs a value whenever it is given (no signature syntax makes one; built-in definitions may).</summary>
        public bool ValueRequired { get; }

        public bool IsArray { get; }

        /// <summary>The default of a single-value option, or null.</summary>
        public string? Default { get; }

        /// <summary>The default of an array option (empty when none), or null otherwise.</summary>
        public IReadOnlyList<string>? Defaults { get; }

        public string Description { get; }

        /// <summary>The shortcut letters.</summary>
        public IEnumerable<string> Shortcuts => Shortcut is null ? Enumerable.Empty<string>() : Shortcut.Split('|');
    }

    /// <summary>A parsed signature: the command's name, then its arguments and options in the order written.</summary>
    public sealed class CommandSignature
    {
        public CommandSignature(string name, IReadOnlyList<CommandArgument> arguments, IReadOnlyList<CommandOption> options)
        {
            Name = name;
            Arguments = arguments;
            Options = options;
        }

        public string Name { get; }
        public IReadOnlyList<CommandArgument> Arguments { get; }
        public IReadOnlyList<CommandOption> Options { get; }
    }

    /// <summary>
    /// A port of Laravel's <c>Illuminate\Console\Parser</c> together with the checks Symfony's <c>InputArgument</c>,
    /// <c>InputOption</c> and <c>InputDefinition</c> make, so a signature Laravel rejects is rejected with the same message.
    /// </summary>
    public static class SignatureParser
    {
        private static readonly Regex Tokens = new Regex(@"\{\s*(.*?)\s*\}", RegexOptions.CultureInvariant);
        private static readonly Regex NameRegex = new Regex(@"[^\s]+", RegexOptions.CultureInvariant);
        private static readonly Regex OptionToken = new Regex(@"^-{2,}(.*)", RegexOptions.CultureInvariant);
        private static readonly Regex DescriptionSplit = new Regex(@"\s+:\s+", RegexOptions.CultureInvariant);
        private static readonly Regex ShortcutSplit = new Regex(@"\s*\|\s*", RegexOptions.CultureInvariant);
        private static readonly Regex ArrayDefault = new Regex(@"(.+)\=\*(.+)", RegexOptions.CultureInvariant);
        private static readonly Regex ValueDefault = new Regex(@"(.+)\=(.+)", RegexOptions.CultureInvariant);
        private static readonly Regex ListSplit = new Regex(@",\s?", RegexOptions.CultureInvariant);
        private static readonly Regex ShortcutParts = new Regex(@"(\|)-?", RegexOptions.CultureInvariant);

        /// <summary>Parses a signature. Throws <see cref="SignatureException"/> with Laravel's or Symfony's message.</summary>
        public static CommandSignature Parse(string expression)
        {
            if (expression is null)
                throw new ArgumentNullException(nameof(expression));
            var nameMatch = NameRegex.Match(expression);
            if (!nameMatch.Success)
                throw new SignatureException("Unable to determine command name from signature.");
            var arguments = new List<CommandArgument>();
            var options = new List<CommandOption>();
            foreach (Match match in Tokens.Matches(expression))
            {
                var token = match.Groups[1].Value;
                var option = OptionToken.Match(token);
                if (option.Success)
                    options.Add(ParseOption(option.Groups[1].Value));
                else
                    arguments.Add(ParseArgument(token));
            }
            options = Validate(arguments, options);
            return new CommandSignature(nameMatch.Value, arguments, options);
        }

        /// <summary>The name a signature declares (its first word), without parsing the rest.</summary>
        public static string? NameOf(string expression)
        {
            var match = NameRegex.Match(expression ?? "");
            return match.Success ? match.Value : null;
        }

        private static (string Token, string Description) ExtractDescription(string token)
        {
            var parts = DescriptionSplit.Split(token.Trim(), 2);
            return parts.Length == 2 ? (parts[0], parts[1]) : (token, "");
        }

        private static CommandArgument ParseArgument(string raw)
        {
            var (token, description) = ExtractDescription(raw);
            if (token.EndsWith("?*", StringComparison.Ordinal))
                return Argument(token.Trim('?', '*'), required: false, isArray: true, description, null);
            if (token.EndsWith("*", StringComparison.Ordinal))
                return Argument(token.Trim('*'), required: true, isArray: true, description, null);
            if (token.EndsWith("?", StringComparison.Ordinal))
                return Argument(token.Trim('?'), required: false, isArray: false, description, null);
            var match = ArrayDefault.Match(token);
            if (match.Success)
                return Argument(match.Groups[1].Value, required: false, isArray: true, description, ListSplit.Split(match.Groups[2].Value));
            match = ValueDefault.Match(token);
            if (match.Success)
                return Argument(match.Groups[1].Value, required: false, isArray: false, description, match.Groups[2].Value);
            return Argument(token, required: true, isArray: false, description, null);
        }

        private static CommandArgument Argument(string name, bool required, bool isArray, string description, object? defaultValue)
        {
            if (required && defaultValue != null)
                throw new SignatureException("Cannot set a default value except for InputArgument::OPTIONAL mode.");
            return new CommandArgument(name, required, isArray, defaultValue as string, defaultValue as string[], description);
        }

        private static CommandOption ParseOption(string raw)
        {
            var (token, description) = ExtractDescription(raw);
            var parts = ShortcutSplit.Split(token, 2);
            string? shortcut = null;
            if (parts.Length == 2)
            {
                shortcut = parts[0];
                token = parts[1];
            }
            if (token.EndsWith("=", StringComparison.Ordinal))
                return Option(token.Trim('='), shortcut, isArray: false, acceptsValue: true, description, null);
            if (token.EndsWith("=*", StringComparison.Ordinal))
                return Option(token.Trim('=', '*'), shortcut, isArray: true, acceptsValue: true, description, null);
            var match = ArrayDefault.Match(token);
            if (match.Success)
                return Option(match.Groups[1].Value, shortcut, isArray: true, acceptsValue: true, description, ListSplit.Split(match.Groups[2].Value));
            match = ValueDefault.Match(token);
            if (match.Success)
                return Option(match.Groups[1].Value, shortcut, isArray: false, acceptsValue: true, description, match.Groups[2].Value);
            return Option(token, shortcut, isArray: false, acceptsValue: false, description, null);
        }

        // Symfony's InputOption constructor.
        private static CommandOption Option(string name, string? shortcut, bool isArray, bool acceptsValue, string description, object? defaultValue)
        {
            if (name.StartsWith("--", StringComparison.Ordinal))
                name = name.Substring(2);
            if (name.Length == 0)
                throw new SignatureException("An option name cannot be empty.");
            if (shortcut == "")
                shortcut = null;
            if (shortcut != null)
            {
                var pieces = ShortcutParts.Split(shortcut.TrimStart('-')).Where(p => p.Length > 0 && p != "|");
                shortcut = string.Join("|", pieces);
                if (shortcut.Length == 0)
                    throw new SignatureException("An option shortcut cannot be empty.");
            }
            return new CommandOption(name, shortcut, acceptsValue, valueRequired: false, isArray, defaultValue as string, defaultValue as string[], description);
        }

        // Symfony's InputDefinition::addArgument and addOption. Returns the options as the definition holds them: one per
        // name, an identical later definition replacing the earlier one in its place ($this->options[$name] = $option).
        private static List<CommandOption> Validate(List<CommandArgument> arguments, List<CommandOption> options)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            CommandArgument? lastArray = null, lastOptional = null;
            foreach (var argument in arguments)
            {
                if (!names.Add(argument.Name))
                    throw new SignatureException($"An argument with name \"{argument.Name}\" already exists.");
                if (lastArray != null)
                    throw new SignatureException($"Cannot add a required argument \"{argument.Name}\" after an array argument \"{lastArray.Name}\".");
                if (argument.Required && lastOptional != null)
                    throw new SignatureException($"Cannot add a required argument \"{argument.Name}\" after an optional one \"{lastOptional.Name}\".");
                if (argument.IsArray)
                    lastArray = argument;
                if (!argument.Required)
                    lastOptional = argument;
            }
            var optionsByName = new Dictionary<string, CommandOption>(StringComparer.Ordinal);
            var shortcuts = new Dictionary<string, CommandOption>(StringComparer.Ordinal);
            var result = new List<CommandOption>();
            foreach (var option in options)
            {
                var duplicate = optionsByName.TryGetValue(option.Name, out var existing);
                if (duplicate && !SameOption(existing!, option))
                    throw new SignatureException($"An option named \"{option.Name}\" already exists.");
                foreach (var shortcut in option.Shortcuts)
                    if (shortcuts.TryGetValue(shortcut, out var owner) && !SameOption(owner, option))
                        throw new SignatureException($"An option with shortcut \"{shortcut}\" already exists.");
                if (duplicate)
                    result[result.IndexOf(existing!)] = option;
                else
                    result.Add(option);
                optionsByName[option.Name] = option;
                foreach (var shortcut in option.Shortcuts)
                    shortcuts[shortcut] = option;
            }
            return result;
        }

        // The options Laravel's application adds to every command: name, shortcut, accepts a value.
        private static readonly (string Name, string? Shortcut, bool AcceptsValue)[] ApplicationOptions =
        {
            ("help", "h", false), ("silent", null, false), ("quiet", "q", false), ("version", "V", false), ("ansi", null, false),
            ("no-ansi", null, false), ("no-interaction", "n", false), ("env", null, true), ("verbose", "v|vv|vvv", false),
        };

        /// <summary>
        /// The message Symfony's <c>mergeApplicationDefinition</c> would throw for <paramref name="signature"/> (an option or shortcut
        /// that clashes with one every command already has), or null.
        /// </summary>
        public static string? DefaultOptionConflict(CommandSignature signature)
        {
            if (signature == null)
                throw new ArgumentNullException(nameof(signature));
            foreach (var (name, shortcut, acceptsValue) in ApplicationOptions)
            {
                var mine = signature.Options.FirstOrDefault(o => o.Name == name);
                if (mine != null)
                {
                    if (mine.Shortcut != shortcut || mine.AcceptsValue != acceptsValue || mine.IsArray)
                        return $"An option named \"{name}\" already exists.";
                    continue;
                }
                if (shortcut == null)
                    continue;
                foreach (var letter in shortcut.Split('|'))
                {
                    if (signature.Options.Any(o => o.Shortcuts.Contains(letter)))
                        return $"An option with shortcut \"{letter}\" already exists.";
                }
            }
            return null;
        }

        // InputOption::equals.
        private static bool SameOption(CommandOption a, CommandOption b)
            => a.Name == b.Name && a.Shortcut == b.Shortcut && a.AcceptsValue == b.AcceptsValue && a.ValueRequired == b.ValueRequired && a.IsArray == b.IsArray
               && a.Default == b.Default && (a.Defaults ?? Array.Empty<string>()).SequenceEqual(b.Defaults ?? Array.Empty<string>());
    }
}

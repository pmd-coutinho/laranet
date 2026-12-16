using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Auth;

/// <summary>
/// M17: implements <c>IAuthenticatableModel&lt;T&gt;</c> (Laravel's <c>Authenticatable</c> trait) for a partial class
/// marked <c>[Authenticatable]</c>, and <c>IHasApiTokens</c> plus <c>TokenCan</c>/<c>TokenCant</c> (Sanctum's
/// <c>HasApiTokens</c>) for one also marked <c>[HasApiTokens]</c>. Conventions: identifier <c>Id</c> (int, long,
/// short, Guid or string), password hash <c>Password</c>, optional remember token <c>RememberToken</c>; credential
/// keys are the other string properties, by column name (snake_case) or property name. Errors: LN240 to LN246.
/// </summary>
[Generator]
public sealed class AuthenticatableGenerator : IIncrementalGenerator
{
    private const string Ns = "LaraNet.Core.Auth";

    internal static readonly DiagnosticDescriptor NotPartial = Descriptor("LN240", "Authenticatable type must be partial",
        "'{0}' is marked [{1}] and must be declared partial (with every containing type), so the generator can implement it");
    internal static readonly DiagnosticDescriptor BadIdentifier = Descriptor("LN241", "Authenticatable identifier missing or unsupported",
        "'{0}' needs an identifier property: {1}");
    internal static readonly DiagnosticDescriptor BadPassword = Descriptor("LN242", "Authenticatable password missing or unsupported",
        "'{0}' needs a password hash property: {1}");
    internal static readonly DiagnosticDescriptor BadRememberToken = Descriptor("LN243", "Authenticatable remember token unsupported",
        "'{0}' cannot use its remember token: {1}");
    internal static readonly DiagnosticDescriptor TokensWithoutUser = Descriptor("LN244", "[HasApiTokens] without [Authenticatable]",
        "'{0}' is marked [HasApiTokens] but not [Authenticatable]: API tokens belong to an authenticatable user");
    internal static readonly DiagnosticDescriptor Unsupported = Descriptor("LN245", "Unsupported authenticatable type",
        "'{0}' cannot be marked [Authenticatable]: {1}");
    internal static readonly DiagnosticDescriptor HandWritten = Descriptor("LN246", "Authenticatable implemented twice",
        "'{0}' is marked [Authenticatable] but already implements {1} itself; remove the attribute or the hand-written implementation");

    private static DiagnosticDescriptor Descriptor(string id, string title, string format)
        => new(id, title, format, "LaraNet.Auth", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var users = context.SyntaxProvider.ForAttributeWithMetadataName(
            Ns + ".AuthenticatableAttribute",
            static (node, _) => node is ClassDeclarationSyntax,
            static (ctx, ct) => UserModel.Create(ctx, ct));
        context.RegisterSourceOutput(users, static (spc, model) => Emit(spc, model));

        var tokensOnly = context.SyntaxProvider.ForAttributeWithMetadataName(
            Ns + ".HasApiTokensAttribute",
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) =>
            {
                var type = (INamedTypeSymbol)ctx.TargetSymbol;
                var marked = type.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == Ns + ".AuthenticatableAttribute");
                return marked ? null : new Problem(type.ToDisplayString(), LocationInfo.From(ctx.TargetNode));
            })
            .Where(static p => p is not null);
        context.RegisterSourceOutput(tokensOnly, static (spc, problem) =>
            spc.ReportDiagnostic(Diagnostic.Create(TokensWithoutUser, problem!.Location?.ToLocation(), problem.Display)));
    }

    private static void Emit(SourceProductionContext spc, UserModel model)
    {
        if (model.Error is { } error)
        {
            spc.ReportDiagnostic(Diagnostic.Create(error.Descriptor, model.Location?.ToLocation(), model.Display, error.Message));
            return;
        }
        spc.AddSource(model.HintName, model.Source);
    }

    internal sealed record Problem(string Display, LocationInfo? Location);

    internal sealed record ErrorInfo(DiagnosticDescriptor Descriptor, string Message);

    internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
    {
        public Location ToLocation() => Location.Create(Path, Span, Lines);

        public static LocationInfo? From(SyntaxNode node)
        {
            var target = node is TypeDeclarationSyntax type ? type.Identifier.GetLocation() : node.GetLocation();
            return target.SourceTree is null ? null : new LocationInfo(target.SourceTree.FilePath, target.SourceSpan, target.GetLineSpan().Span);
        }
    }

    internal sealed record UserModel(string Display, LocationInfo? Location, ErrorInfo? Error, string HintName, string Source)
    {
        public static UserModel Create(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
        {
            var type = (INamedTypeSymbol)ctx.TargetSymbol;
            var display = type.ToDisplayString();
            var location = LocationInfo.From(ctx.TargetNode);
            UserModel Fail(DiagnosticDescriptor descriptor, string message) => new(display, location, new ErrorInfo(descriptor, message), string.Empty, string.Empty);

            for (var t = type; t is not null; t = t.ContainingType)
            {
                var partial = t.DeclaringSyntaxReferences.Any(r => r.GetSyntax(ct) is TypeDeclarationSyntax d && d.Modifiers.Any(m => m.Text == "partial"));
                if (!partial)
                    return Fail(NotPartial, "Authenticatable");
            }
            if (type.IsGenericType || type.ContainingType?.IsGenericType == true)
                return Fail(Unsupported, "generic types are not supported");
            if (type.IsStatic || type.IsAbstract)
                return Fail(Unsupported, "the type must be a concrete, non-static class");
            foreach (var iface in type.Interfaces)
            {
                var name = iface.OriginalDefinition.ToDisplayString();
                if (name == Ns + ".IAuthenticatable" || name.StartsWith(Ns + ".IAuthenticatableModel<", StringComparison.Ordinal))
                    return Fail(HandWritten, iface.ToDisplayString());
            }

            var attribute = ctx.Attributes[0];
            string? Named(string key) => attribute.NamedArguments.FirstOrDefault(a => a.Key == key).Value.Value as string;
            var identifierName = Named("Identifier");
            var passwordName = Named("Password");
            var rememberName = Named("RememberToken");

            var properties = AllProperties(type);

            // Identifier.
            var identifier = Find(properties, identifierName ?? "Id");
            if (identifier is null)
                return Fail(BadIdentifier, identifierName is null ? "no property named 'Id'; name one with [Authenticatable(Identifier = nameof(...))]" : $"no property named '{identifierName}'");
            var idKind = IdentifierKind(identifier.Type);
            if (idKind is null)
                return Fail(BadIdentifier, $"'{identifier.Name}' is {identifier.Type.ToDisplayString()}; an identifier is int, long, short, Guid or string");
            if (identifier.GetMethod is null || identifier.GetMethod.DeclaredAccessibility != Accessibility.Public)
                return Fail(BadIdentifier, $"'{identifier.Name}' needs a public getter");

            // Password.
            var password = Find(properties, passwordName ?? "Password");
            if (password is null)
                return Fail(BadPassword, passwordName is null ? "no property named 'Password'; name one with [Authenticatable(Password = nameof(...))]" : $"no property named '{passwordName}'");
            if (!IsString(password.Type))
                return Fail(BadPassword, $"'{password.Name}' is {password.Type.ToDisplayString()}; the password hash is a string");
            if (!Settable(password))
                return Fail(BadPassword, $"'{password.Name}' needs a getter and a setter (not init), so a rehash on login can store the new hash");

            // Remember token (optional by convention, required when named).
            var remember = Find(properties, rememberName ?? "RememberToken");
            if (remember is null && rememberName is not null)
                return Fail(BadRememberToken, $"no property named '{rememberName}'");
            if (remember is not null && !IsString(remember.Type))
                return Fail(BadRememberToken, $"'{remember.Name}' is {remember.Type.ToDisplayString()}; the remember token is a string");
            if (remember is not null && !Settable(remember))
                return Fail(BadRememberToken, $"'{remember.Name}' needs a getter and a setter (not init), so logout can rotate the token");

            var hasTokens = type.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() == Ns + ".HasApiTokensAttribute");

            // Credentials: every other public string property with a public getter.
            var credentials = new List<(string Column, string Property)>();
            foreach (var property in properties)
            {
                if (SymbolEqualityComparer.Default.Equals(property, password) || SymbolEqualityComparer.Default.Equals(property, remember))
                    continue;
                if (!IsString(property.Type) || property.GetMethod?.DeclaredAccessibility != Accessibility.Public || property.IsIndexer)
                    continue;
                credentials.Add((SnakeCase(property.Name), property.Name));
            }

            var source = Render(type, identifier, idKind, password, remember, credentials, hasTokens);
            var hint = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty).Replace('<', '_').Replace('>', '_') + ".Authenticatable.g.cs";
            return new UserModel(display, location, null, hint, source);
        }

        private static List<IPropertySymbol> AllProperties(INamedTypeSymbol type)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<IPropertySymbol>();
            for (var t = type; t is not null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            {
                foreach (var member in t.GetMembers().OfType<IPropertySymbol>())
                {
                    if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public || member.IsIndexer || member.ExplicitInterfaceImplementations.Length > 0)
                        continue;
                    if (seen.Add(member.Name))
                        result.Add(member);
                }
            }
            return result;
        }

        private static IPropertySymbol? Find(List<IPropertySymbol> properties, string name)
            => properties.FirstOrDefault(p => p.Name == name);

        private static bool IsString(ITypeSymbol type) => type.SpecialType == SpecialType.System_String;

        private static bool Settable(IPropertySymbol property)
            => property.GetMethod is not null && property.SetMethod is { IsInitOnly: false } set && set.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal or Accessibility.Private or Accessibility.Protected;

        private static string? IdentifierKind(ITypeSymbol type) => type.SpecialType switch
        {
            SpecialType.System_Int32 => "int",
            SpecialType.System_Int64 => "long",
            SpecialType.System_Int16 => "short",
            SpecialType.System_String => "string",
            _ => type.ToDisplayString() == "System.Guid" ? "global::System.Guid" : null,
        };

        internal static string SnakeCase(string name)
        {
            var builder = new StringBuilder(name.Length + 4);
            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (char.IsUpper(c))
                {
                    var previousLower = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]));
                    var nextLower = i > 0 && i + 1 < name.Length && char.IsUpper(name[i - 1]) && char.IsLower(name[i + 1]);
                    if (previousLower || nextLower)
                        builder.Append('_');
                    builder.Append(char.ToLowerInvariant(c));
                }
                else
                {
                    builder.Append(c);
                }
            }
            return builder.ToString();
        }

        private static string Literal(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        private static string Render(INamedTypeSymbol type, IPropertySymbol identifier, string idKind, IPropertySymbol password,
            IPropertySymbol? remember, List<(string Column, string Property)> credentials, bool hasTokens)
        {
            var self = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var sb = new StringBuilder();
            sb.AppendLine("// <auto-generated/> by LaraNet.Generators (M17 [Authenticatable])");
            sb.AppendLine("#nullable enable");
            if (!type.ContainingNamespace.IsGlobalNamespace)
            {
                sb.Append("namespace ").Append(type.ContainingNamespace.ToDisplayString()).AppendLine(";");
                sb.AppendLine();
            }

            var containers = new Stack<INamedTypeSymbol>();
            for (var t = type.ContainingType; t is not null; t = t.ContainingType)
                containers.Push(t);
            foreach (var container in containers)
                sb.Append("partial ").Append(container.TypeKind == TypeKind.Struct ? "struct " : container.IsRecord ? "record " : "class ").Append(container.Name).AppendLine(" {");

            sb.Append("partial ").Append(type.IsRecord ? "record " : "class ").Append(type.Name)
              .Append(" : global::LaraNet.Core.Auth.IAuthenticatableModel<").Append(self).Append('>');
            if (hasTokens)
                sb.Append(", global::LaraNet.Core.Auth.IHasApiTokens");
            sb.AppendLine();
            sb.AppendLine("{");

            const string I = "global::LaraNet.Core.Auth.IAuthenticatable";
            var id = identifier.Name;
            var idColumn = SnakeCase(id);
            sb.Append("    string ").Append(I).Append(".GetAuthIdentifierName() => ").Append(Literal(idColumn)).AppendLine(";");
            sb.Append("    string ").Append(I).Append(".GetAuthIdentifier() => ").Append(idKind switch
            {
                "string" => "this." + id + " ?? string.Empty",
                "global::System.Guid" => "this." + id + ".ToString(\"D\")",
                _ => "this." + id + ".ToString(global::System.Globalization.CultureInfo.InvariantCulture)",
            }).AppendLine(";");
            sb.Append("    string ").Append(I).Append(".GetAuthPasswordName() => ").Append(Literal(SnakeCase(password.Name))).AppendLine(";");
            sb.Append("    string? ").Append(I).Append(".GetAuthPassword() => this.").Append(password.Name).AppendLine(";");
            sb.Append("    void ").Append(I).Append(".SetAuthPassword(string hash) => this.").Append(password.Name).AppendLine(" = hash;");
            if (remember is null)
            {
                sb.Append("    string? ").Append(I).AppendLine(".GetRememberToken() => null;");
                sb.Append("    void ").Append(I).AppendLine(".SetRememberToken(string? value) { }");
                sb.Append("    string? ").Append(I).AppendLine(".GetRememberTokenName() => null;");
            }
            else
            {
                sb.Append("    string? ").Append(I).Append(".GetRememberToken() => this.").Append(remember.Name).AppendLine(";");
                sb.Append("    void ").Append(I).Append(".SetRememberToken(string? value) => this.").Append(remember.Name)
                  .Append(remember.NullableAnnotation == NullableAnnotation.NotAnnotated ? " = value ?? string.Empty;" : " = value;").AppendLine();
                sb.Append("    string? ").Append(I).Append(".GetRememberTokenName() => ").Append(Literal(SnakeCase(remember.Name))).AppendLine(";");
            }
            sb.AppendLine();

            var model = "global::LaraNet.Core.Auth.IAuthenticatableModel<" + self + ">";
            var expression = "global::System.Linq.Expressions.Expression<global::System.Func<" + self + ", bool>>";
            sb.Append("    static ").Append(expression).Append("? ").Append(model).AppendLine(".WhereIdentifier(string identifier)");
            sb.AppendLine("    {");
            switch (idKind)
            {
                case "string":
                    sb.Append("        return user => user.").Append(id).AppendLine(" == identifier;");
                    break;
                case "global::System.Guid":
                    sb.AppendLine("        if (!global::System.Guid.TryParse(identifier, out var key))");
                    sb.AppendLine("            return null;");
                    sb.Append("        return user => user.").Append(id).AppendLine(" == key;");
                    break;
                default:
                    sb.Append("        if (!").Append(idKind).AppendLine(".TryParse(identifier, global::System.Globalization.NumberStyles.AllowLeadingSign, global::System.Globalization.CultureInfo.InvariantCulture, out var key))");
                    sb.AppendLine("            return null;");
                    sb.Append("        return user => user.").Append(id).AppendLine(" == key;");
                    break;
            }
            sb.AppendLine("    }");
            sb.AppendLine();

            sb.Append("    static ").Append(expression).Append(' ').Append(model).AppendLine(".WhereCredential(string key, string? value) => key switch");
            sb.AppendLine("    {");
            foreach (var (column, property) in credentials)
            {
                sb.Append("        ").Append(Literal(column));
                if (column != property)
                    sb.Append(" or ").Append(Literal(property));
                sb.Append(" => user => user.").Append(property).AppendLine(" == value,");
            }
            sb.Append("        _ => throw new global::System.ArgumentException(\"'\" + key + \"' is not a credential of ").Append(type.Name)
              .Append(" (expected one of: ").Append(string.Join(", ", credentials.Select(c => c.Column))).AppendLine(").\", nameof(key)),");
            sb.AppendLine("    };");
            sb.AppendLine();
            sb.Append("    static global::System.Collections.Generic.IReadOnlyList<string> ").Append(model).Append(".CredentialKeys { get; } = new string[] { ")
              .Append(string.Join(", ", credentials.Select(c => Literal(c.Column)))).AppendLine(" };");

            if (hasTokens)
            {
                const string T = "global::LaraNet.Core.Auth.IAccessToken";
                sb.AppendLine();
                sb.Append("    private ").Append(T).AppendLine("? __laranetAccessToken;");
                sb.Append("    ").Append(T).AppendLine("? global::LaraNet.Core.Auth.IHasApiTokens.CurrentAccessToken => this.__laranetAccessToken;");
                sb.Append("    void global::LaraNet.Core.Auth.IHasApiTokens.WithAccessToken(").Append(T).AppendLine("? token) => this.__laranetAccessToken = token;");
                sb.AppendLine("    /// <summary>Sanctum's <c>tokenCan</c>: whether this request's access token grants <paramref name=\"ability\"/>.</summary>");
                sb.AppendLine("    public bool TokenCan(string ability) => this.__laranetAccessToken is { } token && token.Can(ability);");
                sb.AppendLine("    /// <summary>Sanctum's <c>tokenCant</c>.</summary>");
                sb.AppendLine("    public bool TokenCant(string ability) => !this.TokenCan(ability);");
            }

            sb.AppendLine("}");
            foreach (var _ in containers)
                sb.AppendLine("}");
            return sb.ToString();
        }
    }
}

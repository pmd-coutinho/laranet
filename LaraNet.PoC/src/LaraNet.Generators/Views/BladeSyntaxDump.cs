using System.Collections.Generic;
using System.Text;

namespace LaraNet.Generators.Views;

/// <summary>
/// Prints the parsed form of a template, one node per line, for parser tests and for debugging a template that does
/// not render as expected. The parser itself stays internal.
/// </summary>
public static class BladeSyntaxDump
{
    public static string Dump(string template)
    {
        var document = BladeParser.Parse(template);
        var builder = new StringBuilder();
        if (document.Model?.Arguments is { } model)
            builder.Append("model ").Append(model.Trim().Text).Append('\n');
        if (document.Props?.Arguments is { } props)
            builder.Append("props ").Append(props.Trim().Text).Append('\n');
        if (document.Extends?.Arguments is { } extends)
            builder.Append("extends ").Append(extends.Trim().Text).Append('\n');
        foreach (var use in document.Uses)
            builder.Append("use ").Append(use.Arguments?.Trim().Text).Append('\n');
        Write(builder, document.Nodes, 0);
        foreach (var error in document.Errors)
            builder.Append("error ").Append(error.Kind).Append(" @").Append(error.Start).Append('+').Append(error.Length)
                .Append(": ").Append(error.Message).Append('\n');
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, List<BladeNode> nodes, int depth)
    {
        foreach (var node in nodes)
        {
            builder.Append(' ', depth * 2);
            switch (node)
            {
                case TextNode text:
                    builder.Append("text ").Append(BladeEmitter.Literal(text.Text)).Append('\n');
                    break;
                case EchoNode echo:
                    builder.Append(echo.Raw ? "raw " : "echo ").Append(echo.Expression.Text).Append(" @").Append(echo.Expression.Start).Append('\n');
                    break;
                case DirectiveNode directive:
                    builder.Append('@').Append(directive.Name);
                    if (directive.Arguments is { } args)
                        builder.Append('(').Append(args.Text).Append(')');
                    builder.Append('\n');
                    break;
                case ConditionalNode conditional:
                    builder.Append("conditional\n");
                    foreach (var branch in conditional.Branches)
                    {
                        builder.Append(' ', depth * 2 + 2).Append(branch.Kind);
                        if (branch.Condition is { } condition)
                            builder.Append(' ').Append(condition.Text);
                        builder.Append('\n');
                        Write(builder, branch.Body, depth + 2);
                    }
                    break;
                case ForeachNode loop:
                    builder.Append(loop.IsForelse ? "forelse " : "foreach ").Append(loop.Header.Text).Append('\n');
                    Write(builder, loop.Body, depth + 1);
                    if (loop.Empty is not null)
                    {
                        builder.Append(' ', depth * 2).Append("empty\n");
                        Write(builder, loop.Empty, depth + 1);
                    }
                    break;
                case LoopNode loop:
                    builder.Append(loop.Kind).Append(' ').Append(loop.Header.Text).Append('\n');
                    Write(builder, loop.Body, depth + 1);
                    break;
                case SectionNode section:
                    builder.Append("section ").Append(section.Name);
                    if (section.Inline is { } inline)
                        builder.Append(" = ").Append(inline.Text);
                    if (section.Show)
                        builder.Append(" show");
                    builder.Append('\n');
                    Write(builder, section.Body, depth + 1);
                    break;
                case PushNode push:
                    builder.Append(push.Prepend ? "prepend " : "push ").Append(push.Stack).Append('\n');
                    Write(builder, push.Body, depth + 1);
                    break;
                case ComponentNode component:
                    builder.Append("component ").Append(component.Name);
                    WriteAttributes(builder, component.Attributes);
                    builder.Append('\n');
                    Write(builder, component.Children, depth + 1);
                    break;
                case SlotNode slot:
                    builder.Append("slot ").Append(slot.Name);
                    WriteAttributes(builder, slot.Attributes);
                    builder.Append('\n');
                    Write(builder, slot.Body, depth + 1);
                    break;
            }
        }
    }

    private static void WriteAttributes(StringBuilder builder, List<ComponentAttribute> attributes)
    {
        foreach (var attribute in attributes)
        {
            builder.Append(' ').Append(attribute.Kind switch
            {
                AttributeKind.Bound => ":",
                AttributeKind.Flag => "?",
                _ => string.Empty,
            }).Append(attribute.Name);
            if (attribute.Kind != AttributeKind.Flag)
                builder.Append("=[").Append(attribute.Value.Text).Append(']');
        }
    }
}

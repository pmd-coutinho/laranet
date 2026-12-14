using System.Text;
using LaraNet.Core.Auth;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using PoC.Data;

namespace PoC.App.App.Http.Views;

/// <summary>
/// M9 pages as plain HTML strings. Every value from a user or the database goes through Html.Encode.
/// M10's Blade-style views replace this class.
/// </summary>
public static class Pages
{
    public static Response Layout(Request request, string title, string content, int statusCode = 200)
    {
        var user = request.GetUser<AuthenticatedAuthor>();
        var html = new StringBuilder(1024);
        html.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>")
            .Append(Html.Encode(title)).Append(" · LaraNet Publishing</title>")
            .Append("<link rel=\"stylesheet\" href=\"/css/app.css\"></head><body><nav><a href=\"/\">Home</a> <a href=\"/posts\">Posts</a> ");
        if (user is null)
        {
            html.Append("<a href=\"/login\">Sign in</a>");
        }
        else
        {
            html.Append("<a href=\"/posts/create\">New draft</a> <span class=\"user\" data-user-id=\"").Append(user.IdText).Append("\">")
                .Append(Html.Encode(user.Name)).Append("</span> <form method=\"post\" action=\"/logout\" class=\"inline\">")
                .Append(Html.CsrfField(request)).Append("<button type=\"submit\">Sign out</button></form>");
        }
        html.Append("</nav><main>");
        if (request.Session().Get("status") is { } status)
            html.Append("<p class=\"flash\" role=\"status\">").Append(Html.Encode(status)).Append("</p>");
        html.Append("<h1>").Append(Html.Encode(title)).Append("</h1>").Append(content).Append("</main></body></html>");
        return Response.Html(html.ToString(), statusCode);
    }

    /// <summary>A text input that shows the old value and its first error.</summary>
    public static string Field(Request request, string name, string label, string? value, string type = "text")
        => $"<label>{Html.Encode(label)} <input type=\"{type}\" name=\"{name}\" value=\"{Html.Encode(type == "password" ? null : request.Old(name, value))}\"></label>" +
           ErrorFor(request, name);

    public static string TextArea(Request request, string name, string label, string? value)
        => $"<label>{Html.Encode(label)} <textarea name=\"{name}\">{Html.Encode(request.Old(name, value))}</textarea></label>" + ErrorFor(request, name);

    public static string ErrorFor(Request request, string name)
        => request.Error(name) is { } message ? $"<p class=\"error\" data-field=\"{name}\">{Html.Encode(message)}</p>" : string.Empty;
}

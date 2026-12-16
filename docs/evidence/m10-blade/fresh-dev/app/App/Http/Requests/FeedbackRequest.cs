using LaraNet.Core.Http;

namespace PoC.App.App.Http.Requests;

/// <summary>The "Report a problem" form. Bound from the form body on the web route.</summary>
public sealed record FeedbackRequest(string Email, string Message, string Category) : IFormRequest
{
    public static readonly string[] Categories = ["bug", "idea", "other"];

    public Dictionary<string, string[]>? Validate()
    {
        Dictionary<string, string[]>? errors = null;
        if (string.IsNullOrWhiteSpace(Email))
            (errors ??= new())["email"] = ["The email field is required."];
        else if (!Email.Contains('@'))
            (errors ??= new())["email"] = ["The email field must be a valid email address."];
        if (string.IsNullOrWhiteSpace(Message))
            (errors ??= new())["message"] = ["The message field is required."];
        else if (Message.Length > 500)
            (errors ??= new())["message"] = ["The message field must not be greater than 500 characters."];
        if (string.IsNullOrEmpty(Category) || Array.IndexOf(Categories, Category) < 0)
            (errors ??= new())["category"] = ["The selected category is invalid."];
        return errors;
    }
}

using System.ComponentModel.DataAnnotations;
using BenchmarkDotNet.Attributes;
using FluentValidation;
using IssueTracker.Domain;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Validation;

namespace Backlog.M15;

/// <summary>
/// M15: one issue-tracker create request validated four ways, on the same rules and messages (SPEC.md):
/// LaraNet's rules (the sample's <c>CreateIssueRequest</c>, copied here with its generated validation data), the
/// hand-written check it replaced (<c>IssueRules.ValidateCreate</c>), FluentValidation and DataAnnotations. Each
/// returns the errors by field (null when valid), as the dispatcher needs them for a 422. Title is trimmed first,
/// as the sample does.
/// </summary>
[MemoryDiagnoser]
public class ValidationBenchmarks
{
    [Params(true, false)]
    public bool Valid { get; set; }

    private CreateIssueRequest _form = null!;
    private CreateIssueDto _dto = null!;
    private readonly CreateIssueValidator _fluent = new();

    [GlobalSetup]
    public void Setup()
    {
        _form = Valid
            ? new CreateIssueRequest("Fix the login redirect", "Steps: sign in, open a draft, press back.", "high")
            : new CreateIssueRequest("  ", null!, "urgent");
        _dto = new CreateIssueDto { Title = _form.Title, Description = _form.Description, Priority = _form.Priority };
        // Each implementation must agree on pass/fail.
        if ((LaraNetRules() is null) != Valid || (HandWritten() is null) != Valid || (Fluent() is null) != Valid || (DataAnnotations() is null) != Valid)
            throw new InvalidOperationException("The implementations disagree.");
    }

    [Benchmark(Baseline = true)]
    public Dictionary<string, string[]>? HandWritten()
        => IssueRules.ValidateCreate(_form.Title, _form.Description, _form.Priority);

    [Benchmark]
    public Dictionary<string, string[]>? LaraNetRules()
        => FormValidation.Run(_form, ValidationMessages.Default);

    [Benchmark]
    public Dictionary<string, string[]>? Fluent()
    {
        var result = _fluent.Validate(_dto);
        return result.IsValid ? null : new Dictionary<string, string[]>(result.ToDictionary());
    }

    [Benchmark]
    public Dictionary<string, string[]>? DataAnnotations()
    {
        var dto = new CreateIssueDto { Title = _dto.Title?.Trim(), Description = _dto.Description, Priority = _dto.Priority };
        var results = new List<ValidationResult>();
        if (System.ComponentModel.DataAnnotations.Validator.TryValidateObject(dto, new ValidationContext(dto), results, validateAllProperties: true))
            return null;
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var r in results)
            foreach (var member in r.MemberNames)
                errors[member] = errors.TryGetValue(member, out var list) ? [.. list, r.ErrorMessage!] : [r.ErrorMessage!];
        return errors;
    }
}

// A copy of samples/IssueTracker.LaraNet/Requests.cs (the sample builds against a packed LaraNet.Core).
public sealed record CreateIssueRequest(string Title, string? Description, string Priority) : IFormRequest
{
    public RuleSet Rules() => new()
    {
        ["title"] = "required|string|between:3,120",
        ["description"] = "nullable|string|max:2000",
        ["priority"] = ["required", Rule.In(IssuePriority.Low, IssuePriority.Normal, IssuePriority.High)],
    };

    public IReadOnlyDictionary<string, string> Messages() => IssueValidation.Messages;

    public void PrepareForValidation(ValidationArray data) => IssueValidation.TrimTitle(data);
}

internal static class IssueValidation
{
    public static readonly IReadOnlyDictionary<string, string> Messages = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["title.required"] = IssueRules.TitleRequired,
        ["title"] = IssueRules.TitleLength,
        ["description"] = IssueRules.DescriptionLength,
        ["priority"] = IssueRules.PriorityInvalid,
        ["status"] = IssueRules.StatusInvalid,
        ["limit"] = IssueRules.LimitInvalid,
    };

    public static void TrimTitle(ValidationArray data)
    {
        if (data["title"] is string title)
            data.Set("title", title.Trim());
    }
}

public sealed class CreateIssueDto
{
    [Required(ErrorMessage = IssueRules.TitleRequired)]
    [StringLength(IssueRules.TitleMaxLength, MinimumLength = IssueRules.TitleMinLength, ErrorMessage = IssueRules.TitleLength)]
    public string? Title { get; set; }

    [MaxLength(IssueRules.DescriptionMaxLength, ErrorMessage = IssueRules.DescriptionLength)]
    public string? Description { get; set; }

    [Required(ErrorMessage = IssueRules.PriorityInvalid)]
    [AllowedValues(IssuePriority.Low, IssuePriority.Normal, IssuePriority.High, ErrorMessage = IssueRules.PriorityInvalid)]
    public string? Priority { get; set; }
}

public sealed class CreateIssueValidator : AbstractValidator<CreateIssueDto>
{
    public CreateIssueValidator()
    {
        RuleFor(x => x.Title).Cascade(CascadeMode.Stop)
            .Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage(IssueRules.TitleRequired)
            .Must(t => t!.Trim().Length is >= IssueRules.TitleMinLength and <= IssueRules.TitleMaxLength).WithMessage(IssueRules.TitleLength);
        RuleFor(x => x.Description).MaximumLength(IssueRules.DescriptionMaxLength).WithMessage(IssueRules.DescriptionLength);
        RuleFor(x => x.Priority).Must(IssuePriority.IsValid).WithMessage(IssueRules.PriorityInvalid);
    }
}

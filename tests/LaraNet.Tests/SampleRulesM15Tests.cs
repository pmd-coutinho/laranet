extern alias Sample;

using IssueTracker.Domain;
using IssueTracker.LaraNet;
using LaraNet.Core.Localization;
using LaraNet.Core.Validation;
using Publishing.Data;
using Xunit;
using CreateDraftRequest = Sample::Publishing.App.App.Http.Requests.CreateDraftRequest;
using UpdateDraftRequest = Sample::Publishing.App.App.Http.Requests.UpdateDraftRequest;

namespace LaraNet.Tests;

/// <summary>
/// M15: the sample apps' forms moved from hand-written checks to Laravel rules. Over a grid of inputs, the rules give
/// the same errors (keys, order and messages) as the checks they replace, which stay in the domain for the hosts
/// without LaraNet's validator. The differences the migration accepts are listed in the M15 decision record.
/// </summary>
public sealed class SampleRulesM15Tests
{
    private static readonly string?[] Titles =
        [null, "", "  ", "  ", "ab", " ab ", "abc", "  abc  ", new string('x', 120), new string('x', 121), " " + new string('x', 120) + " ", "Fix\0it", "Ünïcödé title"];

    private static readonly string?[] Descriptions = [null, "", "short", new string('d', 2000), new string('d', 2001)];

    private static readonly string?[] Priorities = [null, "", "low", "normal", "high", "LOW", "urgent", " low"];

    private static readonly string?[] Statuses = [null, "", "open", "closed", "Open", "pending"];

    private static void Same(Dictionary<string, string[]>? expected, Dictionary<string, string[]>? actual, string input)
    {
        Assert.True(expected is null == (actual is null || actual.Count == 0), $"{input}: expected {Show(expected)}, got {Show(actual)}");
        if (expected is null)
            return;
        Assert.True(expected.Keys.SequenceEqual(actual!.Keys), $"{input}: keys {Show(expected)} vs {Show(actual)}");
        foreach (var (key, messages) in expected)
            Assert.True(messages.SequenceEqual(actual[key]), $"{input}: {key} {Show(expected)} vs {Show(actual)}");
    }

    private static string Show(Dictionary<string, string[]>? errors)
        => errors is null ? "null" : string.Join("; ", errors.Select(static e => e.Key + "=" + string.Join("|", e.Value)));

    [Fact]
    public void IssueCreateAndUpdate_RulesMatchTheDomainChecks()
    {
        var checkedCases = 0;
        foreach (var title in Titles)
        foreach (var description in Descriptions)
        foreach (var priority in Priorities)
        {
            Same(IssueRules.ValidateCreate(title, description, priority),
                FormValidation.Run(new CreateIssueRequest(title!, description, priority!), ValidationMessages.Default),
                $"create({title}|{description?.Length}|{priority})");
            foreach (var status in Statuses)
            {
                Same(IssueRules.ValidateUpdate(title, description, priority, status),
                    FormValidation.Run(new UpdateIssueRequest(title!, description, priority!, status!), ValidationMessages.Default),
                    $"update({title}|{description?.Length}|{priority}|{status})");
                checkedCases++;
            }
        }
        Assert.True(checkedCases > 2000);
    }

    [Fact]
    public void IssueListQuery_RulesMatchTheDomainChecks()
    {
        int?[] limits = [null, 0, 1, 20, 100, 101, -5];
        foreach (var status in Statuses)
        foreach (var limit in limits)
            Same(IssueRules.ValidateListQuery(status, limit), FormValidation.Run(new IssueListQuery(status, limit), ValidationMessages.Default), $"list({status}|{limit})");
    }

    [Fact]
    public void IssueSearchQuery_RulesMatchTheDomainChecks()
    {
        string?[] queries = [null, "", " ", "a", "  bug  ", new string('q', 100), new string('q', 101), " " + new string('q', 100) + " ", "tab\there", "nul\0", "del\u007F", " ", " x ", "a b"];
        string?[] priorities = [null, "", "low", "low,high", "low,", ",low", "low,,high", "LOW", "low,urgent", "low\n"];
        string?[] sorts = [null, "", "newest", "oldest", "priority", "Newest"];
        int?[] numbers = [null, 0, 1, 100, 101, 1000, 1001, -1];
        foreach (var q in queries)
        foreach (var priority in priorities)
            Check(q, null, priority, null, null, null, null);
        foreach (var status in Statuses)
        foreach (var sort in sorts)
            Check("bug", status, null, null, sort, null, null);
        foreach (var owner in numbers)
        foreach (var page in numbers)
        foreach (var perPage in numbers)
            Check("bug", null, null, owner, null, page, perPage);

        static void Check(string? q, string? status, string? priority, int? owner, string? sort, int? page, int? perPage)
            => Same(IssueRules.ValidateSearch(q, status, priority, owner, sort, page, perPage),
                FormValidation.Run(new IssueSearchQuery(q!, status, priority, owner, sort, page, perPage), ValidationMessages.Default),
                $"search({q}|{status}|{priority}|{owner}|{sort}|{page}|{perPage})");
    }

    private static ValidationMessages AppMessages(string locale)
    {
        var catalog = new TranslationCatalogBuilder()
            .AddAssembly(typeof(ValidationMessages).Assembly, "laranet/framework/lang/")
            .AddAssembly(typeof(CreateDraftRequest).Assembly)
            .Build();
        return new ValidationMessages(new Translator(catalog, locale, "en"), locale);
    }

    [Fact]
    public void Drafts_RulesMatchThePublishingChecks_InBothLocales()
    {
        string?[] slugs = [null, "", "  ", "hello", "hello-world", "Hello", "-a", "a-", "a--b", "a_b", new string('s', 160), new string('s', 161), "ünï"];
        string?[] titles = [null, "", " ", " ", "Title", "Bad\0", new string('t', 200), new string('t', 201), string.Concat(Enumerable.Repeat("🚀", 200)), string.Concat(Enumerable.Repeat("🚀", 201)), new string('t', 201) + "\0"];
        string?[] bodies = [null, "", " ", "Body", "nul\0"];
        var english = AppMessages("en");
        var portuguese = AppMessages("pt");
        foreach (var slug in slugs)
        foreach (var title in titles)
        foreach (var body in bodies)
        {
            var label = $"draft({slug}|{title?.Length}|{body})";
            Same(new CreatePostRequest(slug!, title!, body!).Validate(), FormValidation.Run(new CreateDraftRequest(slug!, title!, body!), english), label);
            Same(new UpdatePostRequest(title!, body!).Validate(), FormValidation.Run(new UpdateDraftRequest(title!, body!), english), label);
            Same(new CreatePostRequest(slug!, title!, body!).Validate(PortugueseLines(portuguese)),
                FormValidation.Run(new CreateDraftRequest(slug!, title!, body!), portuguese), "pt " + label);
        }
    }

    // The publishing checks' message hook, reading the app's renamed pt lines (custom.{field}.{rule}).
    private static Func<string, string, string, string> PortugueseLines(ValidationMessages messages)
        => (field, rule, english) => messages.Line("validation.custom." + field + "." + rule switch
        {
            "null_character" => "not_regex",
            "format" => "regex",
            "required" when field == "body" => "present",
            _ => rule,
        }, rule, field, english);
}

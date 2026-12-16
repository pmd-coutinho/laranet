namespace LaraNet.Core.Validation;

/// <summary>
/// A custom rule (Laravel's <c>ValidationRule</c>): call <c>fail</c> with a message to reject the value. The message
/// may use <c>:attribute</c> and the other placeholders. Mark the class <see cref="IImplicitRule"/> to run it on missing
/// or empty values too; implement <see cref="IDataAwareRule"/> or <see cref="IValidatorAwareRule"/> to see the rest of
/// the data or the validator.
/// </summary>
/// <example>
/// <code>
/// public sealed class Uppercase : ValidationRule
/// {
///     public override void Validate(string attribute, object? value, Action&lt;string&gt; fail)
///     {
///         if (value is not string text || text.ToUpperInvariant() != text)
///             fail("The :attribute must be uppercase.");
///     }
/// }
/// </code>
/// </example>
public abstract class ValidationRule : Rule
{
    /// <summary>Checks <paramref name="value"/>; call <paramref name="fail"/> to reject it.</summary>
    public abstract void Validate(string attribute, object? value, Action<string> fail);

    internal override void Explode(RuleExplosion into) => into.AddObject(this);
}

/// <summary>Runs a custom rule even when the attribute is missing or empty (Laravel's <c>ImplicitRule</c>).</summary>
public interface IImplicitRule;

/// <summary>Receives all the data under validation before the rule runs (Laravel's <c>DataAwareRule</c>).</summary>
public interface IDataAwareRule
{
    void SetData(ValidationArray data);
}

/// <summary>Receives the running validator before the rule runs (Laravel's <c>ValidatorAwareRule</c>).</summary>
public interface IValidatorAwareRule
{
    void SetValidator(Validator validator);
}

/// <summary>A condition on the rows <c>exists</c> and <c>unique</c> count (Laravel's extra where clauses).</summary>
public enum PresenceOperator
{
    /// <summary><c>column = value</c>.</summary>
    Equal,

    /// <summary><c>column &lt;&gt; value</c> (<c>!value</c> in a rule string).</summary>
    NotEqual,

    /// <summary><c>column IS NULL</c> (<c>NULL</c> in a rule string).</summary>
    Null,

    /// <summary><c>column IS NOT NULL</c> (<c>NOT_NULL</c> in a rule string).</summary>
    NotNull,

    /// <summary><c>column IN (values)</c>.</summary>
    In,

    /// <summary><c>column NOT IN (values)</c>.</summary>
    NotIn,
}

/// <summary>One extra condition of an <c>exists</c> or <c>unique</c> rule.</summary>
/// <param name="Column">The column name.</param>
/// <param name="Operator">The comparison.</param>
/// <param name="Value">The value, or for <see cref="PresenceOperator.In"/> and <see cref="PresenceOperator.NotIn"/> an <see cref="IReadOnlyList{T}"/> of values.</param>
public sealed record PresenceCondition(string Column, PresenceOperator Operator, object? Value);

/// <summary>
/// Counts rows for the <c>exists</c> and <c>unique</c> rules (Laravel's <c>PresenceVerifierInterface</c>). LaraNet.Data
/// ships the EF Core implementation (<c>EfPresenceVerifier</c>); register one as a service, or pass it to
/// <see cref="Validator.SetPresenceVerifier"/>. Table and column names come from rule strings: an implementation must
/// quote them as identifiers, never paste them into SQL.
/// </summary>
public interface IPresenceVerifier
{
    /// <summary>
    /// Rows of <paramref name="table"/> where <paramref name="column"/> equals <paramref name="value"/>, leaving out the row
    /// whose <paramref name="idColumn"/> is <paramref name="excludeId"/> when it is not null.
    /// </summary>
    long GetCount(string? connection, string table, string column, object? value, object? excludeId, string? idColumn, IReadOnlyList<PresenceCondition> extra);

    /// <summary>Distinct values of <paramref name="column"/> among <paramref name="values"/> that exist in <paramref name="table"/>.</summary>
    long GetMultiCount(string? connection, string table, string column, IReadOnlyList<object?> values, IReadOnlyList<PresenceCondition> extra);
}

/// <summary>Checks a password against the signed-in user's (the <c>current_password</c> rule).</summary>
public interface ICurrentPasswordVerifier
{
    /// <summary>
    /// True when a user is signed in on <paramref name="guard"/> (the default guard when null) and
    /// <paramref name="password"/> is that user's password.
    /// </summary>
    bool Check(object? password, string? guard);
}

/// <summary>Checks whether a password appeared in a data breach (<c>Password.Uncompromised()</c>).</summary>
public interface IUncompromisedVerifier
{
    /// <summary>True when <paramref name="password"/> appeared at most <paramref name="threshold"/> times in known breaches.</summary>
    bool Verify(string password, int threshold);
}

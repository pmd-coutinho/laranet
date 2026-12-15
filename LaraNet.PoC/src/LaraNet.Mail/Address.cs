using System.Diagnostics.CodeAnalysis;

namespace LaraNet.Mail;

/// <summary>A mail address with an optional display name (Symfony's <c>Address</c>, Laravel's <c>Mailables\Address</c>).</summary>
public sealed record Address
{
    public Address(string email, string? name = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        email = email.Trim();
        // Symfony's Address validates with egulias RFCValidation: an addr-spec (dot-atom or quoted local part, a
        // dot-atom or literal domain) with no control characters; a UTF-8 local part needs SMTPUTF8 when sent.
        if (!Mime.MimeRules.IsAddress(email))
            throw new ArgumentException($"Email \"{email}\" does not comply with addr-spec of RFC 2822.", nameof(email));
        if (name is not null && name.IndexOfAny(['\r', '\n']) >= 0)
            throw new ArgumentException("An address name cannot contain line breaks.", nameof(name));
        Email = email;
        EncodedEmail = Mime.MimeRules.EncodedAddress(email);
        Name = string.IsNullOrEmpty(name) ? null : name;
    }

    public string Email { get; }

    /// <summary>The address as written to headers and the SMTP envelope: an IDN domain in punycode (Symfony's <c>getEncodedAddress</c>).</summary>
    public string EncodedEmail { get; }

    public string? Name { get; }

    /// <summary>Parses <c>"Name &lt;email&gt;"</c> or a bare address, as Symfony's <c>Address::create</c> does.</summary>
    public static Address Parse(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var open = address.LastIndexOf('<');
        if (open >= 0 && address.EndsWith('>'))
        {
            var name = address[..open].Trim().Trim('"');
            return new Address(address[(open + 1)..^1], name.Length == 0 ? null : name);
        }
        return new Address(address);
    }

    public static implicit operator Address(string address) => Parse(address);

    public override string ToString() => Name is null ? Email : $"{Name} <{Email}>";
}

/// <summary>
/// Something mail can be sent to: Laravel's <c>to($user)</c> reads the user's <c>email</c> and <c>name</c>. A
/// notifiable that implements it also gets the mail channel's route from it.
/// </summary>
public interface IMailRecipient
{
    /// <summary>The address mail goes to.</summary>
    string Email { get; }

    /// <summary>The display name, if any.</summary>
    string? Name => null;
}

/// <summary>A recipient argument: an address, a string, an <see cref="IMailRecipient"/>, or several of them.</summary>
public readonly struct Recipients
{
    private readonly IReadOnlyList<Address>? _addresses;

    private Recipients(IReadOnlyList<Address> addresses) => _addresses = addresses;

    public IReadOnlyList<Address> Addresses => _addresses ?? [];

    public static Recipients From(IEnumerable<Address> addresses) => new([.. addresses]);

    public static Recipients From(IEnumerable<IMailRecipient> recipients) => new([.. recipients.Select(static r => new Address(r.Email, r.Name))]);

    public static Recipients From(IEnumerable<string> addresses) => new([.. addresses.Select(Address.Parse)]);

    public static implicit operator Recipients(Address address) => new([address]);

    public static implicit operator Recipients(string address) => new([Address.Parse(address)]);

    public static implicit operator Recipients(Address[] addresses) => new(addresses);

    public static implicit operator Recipients(List<Address> addresses) => new([.. addresses]);

    public static implicit operator Recipients(string[] addresses) => From(addresses);

    [SuppressMessage("Usage", "CA2225", Justification = "From(...) is the named alternative.")]
    public static Recipients Of(IMailRecipient recipient) => new([new Address(recipient.Email, recipient.Name)]);
}

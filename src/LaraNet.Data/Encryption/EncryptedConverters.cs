using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Encryption;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace LaraNet.Data.Encryption;

/// <summary>
/// Laravel's <c>encrypted</c> cast: the column holds <c>Crypt::encryptString($value)</c>, so Laravel and LaraNet read
/// each other's rows with the same <c>APP_KEY</c> (and previous keys, for rows written before a rotation). The column
/// must be text: a payload is longer than its value. Encrypted columns cannot be searched or indexed by value.
/// </summary>
public sealed class EncryptedStringConverter(Encrypter encrypter)
    : ValueConverter<string, string>(
        value => encrypter.EncryptString(value),
        payload => encrypter.DecryptString(payload));

/// <summary>
/// Laravel's <c>encrypted:array</c>, <c>encrypted:json</c>, <c>encrypted:object</c> and <c>encrypted:collection</c> casts:
/// the column holds <c>Crypt::encryptString(json_encode($value))</c>, the value written through a source-generated
/// <see cref="JsonTypeInfo{T}"/> (no reflection).
/// </summary>
public sealed class EncryptedJsonConverter<T>(Encrypter encrypter, JsonTypeInfo<T> typeInfo)
    : ValueConverter<T, string>(
        value => encrypter.EncryptString(JsonSerializer.Serialize(value, typeInfo)),
        payload => JsonSerializer.Deserialize(encrypter.DecryptString(payload), typeInfo)!);

/// <summary>Configures encrypted properties.</summary>
public static class EncryptedPropertyBuilderExtensions
{
    /// <summary>Laravel's <c>'secret' =&gt; 'encrypted'</c>: stores the property encrypted with <paramref name="encrypter"/>; null stays null.</summary>
    public static PropertyBuilder<string> IsEncrypted(this PropertyBuilder<string> property, Encrypter encrypter)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(encrypter);
        return property.HasConversion(new EncryptedStringConverter(encrypter)).HasAnnotation(EncryptedQueryGuard.Annotation, true);
    }

    /// <summary>
    /// Laravel's <c>'options' =&gt; 'encrypted:array'</c> (or <c>encrypted:json</c>): stores the property as encrypted JSON.
    /// Changes inside the value are tracked by comparing its JSON.
    /// </summary>
    public static PropertyBuilder<T> IsEncryptedJson<T>(this PropertyBuilder<T> property, Encrypter encrypter, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(encrypter);
        ArgumentNullException.ThrowIfNull(typeInfo);
        var comparer = new ValueComparer<T>(
            (left, right) => JsonSerializer.Serialize(left!, typeInfo) == JsonSerializer.Serialize(right!, typeInfo),
            value => JsonSerializer.Serialize(value, typeInfo).GetHashCode(StringComparison.Ordinal),
            value => JsonSerializer.Deserialize(JsonSerializer.Serialize(value, typeInfo), typeInfo)!);
        return property.HasConversion(new EncryptedJsonConverter<T>(encrypter, typeInfo), comparer).HasAnnotation(EncryptedQueryGuard.Annotation, true);
    }
}

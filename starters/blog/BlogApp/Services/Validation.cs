using System.Text.RegularExpressions;
using Enigma;

namespace BlogApp;

/// <summary>An error with a machine-readable code and optional per-field messages. Rendered as JSON by the app's OnError.</summary>
public sealed class ApiException(int status, string code, string message, IDictionary<string, string>? fields = null) : HttpException(status, message)
{
    public string Code { get; } = code;

    public IDictionary<string, string>? Fields { get; } = fields;
}

public sealed partial class Validator
{
    private readonly Dictionary<string, string> _errors = [];

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailRegex();

    public string Email(string field, string? value)
    {
        string v = (value ?? "").Trim();
        if (v.Length == 0) { _errors[field] = "Email is required."; }
        else if (v.Length > 254 || !EmailRegex().IsMatch(v)) { _errors[field] = "Enter a valid email address."; }
        return v.ToLowerInvariant();
    }

    public string Password(string field, string? value)
    {
        string v = value ?? "";
        if (v.Length < 8) { _errors[field] = "Password must be at least 8 characters."; }
        else if (v.Length > 128) { _errors[field] = "Password must be at most 128 characters."; }
        return v;
    }

    public string Text(string field, string? value, int min, int max, string label)
    {
        string v = (value ?? "").Trim();
        if (v.Length < min) { _errors[field] = min == 1 ? $"{label} is required." : $"{label} must be at least {min} characters."; }
        else if (v.Length > max) { _errors[field] = $"{label} must be at most {max:N0} characters."; }
        return v;
    }

    public void OneOf(string field, string? value, params string[] allowed)
    {
        if (value != null && !allowed.Contains(value)) { _errors[field] = $"Must be one of: {string.Join(", ", allowed)}."; }
    }

    public void ThrowIfInvalid()
    {
        if (_errors.Count > 0)
        {
            throw new ApiException(422, "validation_failed", "Some fields are invalid.", _errors);
        }
    }
}

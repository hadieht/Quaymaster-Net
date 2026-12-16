using FluentValidation;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Configuration;

namespace Quaymaster.Application.Validation;

/// <summary><c>POST /system/hosts</c> body (strict).</summary>
public sealed record RegisterHostRequest(string? Name, string? Endpoint, HostSafetyOverridesRequest? SafetyOverrides)
{
    /// <summary>Maps a validated request onto the registration (call only after validation succeeded).</summary>
    public HostRegistration ToRegistration() => new(
        Name ?? throw new InvalidOperationException("validated: name"),
        Endpoint ?? throw new InvalidOperationException("validated: endpoint"),
        SafetyOverrides is { } s
            ? RegisterHostRequestValidator.ToOverrides(s)
            : HostSafetyOverrides.None);
}

/// <summary>Optional per-host safety overrides; an omitted member inherits the global setting.</summary>
public sealed record HostSafetyOverridesRequest(
    bool? ReadOnly,
    string[]? ManagedScope,
    string[]? VisibleScope,
    string[]? ProtectedNames,
    string? SelfContainer);

public sealed class RegisterHostRequestValidator : AbstractValidator<RegisterHostRequest>
{
    private const int MaxListItems = 100;
    private const int MaxItemLength = 255;

    /// <param name="global">
    /// The instance's global settings: a host's safety overrides may only tighten <c>QM_READ_ONLY</c>,
    /// <c>QM_MANAGED_SCOPE</c>, <c>QM_VISIBLE_SCOPE</c> and <c>QM_PROTECTED</c>, never loosen them.
    /// </param>
    public RegisterHostRequestValidator(QmConfig global)
    {
        ArgumentNullException.ThrowIfNull(global);
        RuleFor(x => x.Name).Cascade(CascadeMode.Stop)
            .NotNull().WithMessage("Required")
            .Must(HostRules.IsValidName).WithMessage($"Host name must be 1-{HostRules.MaxNameLength} characters: letters, digits, hyphen, underscore")
            .OverridePropertyName("name");
        RuleFor(x => x.Endpoint).Cascade(CascadeMode.Stop)
            .NotNull().WithMessage("Required")
            .Must(HostRules.IsValidEndpoint).WithMessage("Endpoint must start with unix://, tcp:// or docker:// (no whitespace)")
            .OverridePropertyName("endpoint");
        RuleFor(x => x.SafetyOverrides!.ManagedScope).Must(ValidList).WithMessage(ListMessage).OverridePropertyName("safetyOverrides.managedScope").When(x => x.SafetyOverrides is not null);
        RuleFor(x => x.SafetyOverrides!.VisibleScope).Must(ValidList).WithMessage(ListMessage).OverridePropertyName("safetyOverrides.visibleScope").When(x => x.SafetyOverrides is not null);
        RuleFor(x => x.SafetyOverrides!.ProtectedNames).Must(ValidList).WithMessage(ListMessage).OverridePropertyName("safetyOverrides.protectedNames").When(x => x.SafetyOverrides is not null);
        RuleFor(x => x.SafetyOverrides!.SelfContainer)
            .Must(s => s is null || (s.Length is > 0 and <= MaxItemLength && !s.Any(char.IsWhiteSpace)))
            .WithMessage($"String must contain 1-{MaxItemLength} non-whitespace character(s)")
            .OverridePropertyName("safetyOverrides.selfContainer")
            .When(x => x.SafetyOverrides is not null);

        // Global safety is a hard ceiling (checked only once the lists themselves are well-formed).
        RuleFor(x => x.SafetyOverrides!)
            .Custom((s, context) =>
            {
                foreach (var loosening in ToOverrides(s).Loosenings(global))
                {
                    context.AddFailure($"safetyOverrides.{loosening.Field}", loosening.Message);
                }
            })
            .When(x => x.SafetyOverrides is { } s && ValidList(s.ManagedScope) && ValidList(s.VisibleScope) && ValidList(s.ProtectedNames));
    }

    internal static HostSafetyOverrides ToOverrides(HostSafetyOverridesRequest s) =>
        new(s.ReadOnly, s.ManagedScope, s.VisibleScope, s.ProtectedNames, s.SelfContainer);

    private static readonly string ListMessage = $"Expected at most {MaxListItems} non-empty strings of at most {MaxItemLength} character(s)";

    private static bool ValidList(string[]? list) =>
        list is null || (list.Length <= MaxListItems && list.All(s => !string.IsNullOrWhiteSpace(s) && s.Length <= MaxItemLength));
}

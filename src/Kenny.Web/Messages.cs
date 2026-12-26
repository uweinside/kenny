using System.Globalization;
using Kenny.Core.Access;
using Kenny.Core.Ai;
using Kenny.Core.Configuration;
using Kenny.Core.Documents;
using Kenny.Core.Escl;
using Kenny.Core.Jobs;
using Kenny.Core.Ocr;
using Kenny.Core.Rules;
using Kenny.Core.Settings;
using Kenny.Core.Tags;
using Kenny.Core.Transfer;
using Microsoft.Extensions.Localization;

namespace Kenny.Web;

/// <summary>Localized UI text for codes and outcomes returned by Kenny.Core.</summary>
public sealed class Messages(IStringLocalizer<Messages> localizer)
{
    public string this[string key] => localizer[key];

    public string Format(string key, params object[] values) => localizer[key, values];

    public string For(SignInOutcome outcome) => Get(outcome);

    public string For(AccountProblem problem) => problem switch
    {
        AccountProblem.PasswordTooShort => Format("AccountProblem.PasswordTooShort", AccountService.MinPasswordLength),
        AccountProblem.PasswordTooLong => Format("AccountProblem.PasswordTooLong", AccountService.MaxPasswordLength),
        _ => Get(problem),
    };

    public string For(ProbeFailure failure) => Get(failure);

    public string For(PresetProblem problem) => Get(problem);

    /// <summary>Localize the default preset labels without changing configured custom labels.</summary>
    public string For(PresetOptions preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return preset.Label switch
        {
            "Glass - page by page" when string.Equals(preset.Id, "page-by-page", StringComparison.OrdinalIgnoreCase)
                => this["Preset.Glass"],
            "Feeder - one-sided" when string.Equals(preset.Id, "simplex", StringComparison.OrdinalIgnoreCase)
                => this["Preset.Simplex"],
            "Feeder - two-sided" when string.Equals(preset.Id, "duplex", StringComparison.OrdinalIgnoreCase)
                => this["Preset.Duplex"],
            _ => preset.Label,
        };
    }

    public string For(ScannerStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var state = status.State switch
        {
            ScannerState.Idle => this["ScannerState.Idle"],
            ScannerState.Processing => this["ScannerState.Processing"],
            ScannerState.Stopped or ScannerState.Down => this["ScannerState.Stopped"],
            _ => this["ScannerState.Unknown"],
        };
        var feeder = status.Adf switch
        {
            AdfState.Loaded => this["AdfState.Loaded"],
            AdfState.Empty => this["AdfState.Empty"],
            AdfState.Jam => this["AdfState.Jam"],
            AdfState.DoorOpen => this["AdfState.DoorOpen"],
            _ => "",
        };
        return feeder.Length == 0 ? state : Format("ScannerStatus.Format", state, feeder);
    }

    public string For(ScanProblem problem) => Get(problem);

    public string For(JobCommandResult result) => Get(result);

    /// <summary>Why the review queue stayed on the job; null when it moved on.</summary>
    public string? For(ReviewQueueStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step.Outcome switch
        {
            ReviewQueueOutcome.Advanced => null,
            ReviewQueueOutcome.Refused => Format(
                "ReviewQueueOutcome.Refused",
                step.Command is { } command ? For(command) : this["ReviewQueueOutcome.CannotAcceptNow"]),
            _ => this[$"{nameof(ReviewQueueOutcome)}.{step.Outcome}"],
        };
    }

    public string For(JobState state) => Get(state);

    public string For(ProcessingStep step) => Get(step);

    public string For(ProcessingProblem problem) => Get(problem);

    public string For(MistralOcrProblem problem) => Get(problem);

    public string For(OcrEngine engine) => Get(engine);

    /// <summary>US dollars in the active culture, always with cents and more digits below a cent.</summary>
    public string Usd(decimal amount)
    {
        var format = (NumberFormatInfo)CultureInfo.CurrentCulture.NumberFormat.Clone();
        format.CurrencySymbol = "$";
        var precision = amount is > 0 and < 0.01m ? "C3" : "C2";
        return amount.ToString(precision, format);
    }

    /// <summary>A file size in the unit people expect, such as 1.4 GB.</summary>
    public static string Size(long bytes)
    {
        string[] units = ["B", "kB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        for (; value >= 1000 && unit < units.Length - 1; unit++)
            value /= 1000;
        return value.ToString(unit == 0 || value >= 100 ? "N0" : "N1", CultureInfo.CurrentCulture) + " " + units[unit];
    }

    public string For(TransferPhase phase) => Get(phase);

    /// <summary>What went wrong, with the place in the archive or the ID of the document it is about.</summary>
    public string For(TransferFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return failure is { Problem: TransferProblem.NewerVersion or TransferProblem.UnknownCapability, Detail: { } needed }
            ? Format($"{nameof(TransferProblem)}.{failure.Problem}", needed) : Get(failure.Problem);
    }

    public string For(ArchiveWarning warning)
    {
        ArgumentNullException.ThrowIfNull(warning);
        return Format($"{nameof(ArchiveWarningKind)}.{warning.Kind}", warning.Detail ?? "", warning.Count);
    }

    public string For(RestoreBlocker blocker)
    {
        ArgumentNullException.ThrowIfNull(blocker);
        return Format($"{nameof(RestoreBlockerKind)}.{blocker.Kind}",
            blocker.Kind == RestoreBlockerKind.NotEnoughSpace ? Size(blocker.Count) : blocker.Count);
    }

    public string For(AnalysisProblem problem) => Get(problem);

    public string For(ReviewStatus status) => Get(status);

    public string For(ValueGrade grade) => Get(grade);

    public string For(ReviewReason reason) => Get(reason);

    public string For(TagSignal signal) => Get(signal);

    /// <summary>The model's short reason, marked as the model's, with where it stood on the tag.</summary>
    public string ModelReason(ValueCheck check) => check.Verdict switch
    {
        TaggingVerdictKind.Yes => Format("TagSignals.ModelYes", check.Detail ?? ""),
        TaggingVerdictKind.No => Format("TagSignals.ModelNo", check.Detail ?? ""),
        TaggingVerdictKind.Unsure => Format("TagSignals.ModelUnsure", check.Detail ?? ""),
        _ => check.Detail ?? "",
    };

    /// <summary>The label of a checked value. Field and tag names are the archive's German names.</summary>
    public string For(ReviewTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Kind switch
        {
            TargetKind.Tag => Format("TargetKind.TagFormat", target.Name ?? ""),
            _ => target.Kind is TargetKind.Date or TargetKind.Correspondent or TargetKind.DocumentType
                ? Get(target.Kind)
                : target.Name,
        };
    }

    public string For(DraftProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        return problem.Kind switch
        {
            DraftProblemKind.NameTooLong => Format($"DraftProblemKind.{problem.Kind}", problem.Name ?? ""),
            DraftProblemKind.FieldInvalid => Format(
                $"DraftProblemKind.{problem.Kind}",
                problem.Name ?? "",
                problem.FieldProblem is { } fieldProblem ? For(fieldProblem) : this["DraftProblem.InvalidValue"]),
            _ => Get(problem.Kind),
        };
    }

    public string For(FieldValueProblem problem) => Get(problem);

    public string For(DocumentEditProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        return problem.Problem switch
        {
            DocumentCorrectionProblem.FieldInvalid when problem.Detail is not null
                => Format("DocumentCorrectionProblem.FieldInvalidWithDetail", problem.Detail),
            _ => Get(problem.Problem),
        };
    }

    public string For(SettingsProblem problem) => Get(problem);

    public string For(ScannerSettingsProblem problem) => Get(problem);

    public string For(TagProblem problem) => problem switch
    {
        TagProblem.NameTooLong => Format("TagProblem.NameTooLong", TagStore.MaxNameLength),
        TagProblem.RuleTooLong => Format("TagProblem.RuleTooLong", TagStore.MaxRuleLength),
        TagProblem.SubjectInvalid => Format("TagProblem.SubjectInvalid", TagStore.MaxNameLength, TagStore.MaxSubjects, TagStore.MaxTerms),
        _ => Get(problem),
    };

    public string For(TagMode mode) => Get(mode);

    public string For(TagReach reach) => Get(reach);

    public string For(TagTrialProblem problem) => Get(problem);

    public string For(TagTrialOutcome outcome) => Get(outcome);

    /// <summary>Stable English command output for the container's account maintenance command.</summary>
    public static string ForCommand(AccountProblem? problem) => problem switch
    {
        AccountProblem.UsernameInvalid => "A username has 1 to 64 letters, digits and the characters . _ - @, and no spaces.",
        AccountProblem.UsernameTaken => "There is already an account with this username.",
        AccountProblem.DisplayNameInvalid => "The name must have 1 to 100 characters.",
        AccountProblem.LanguageInvalid => "The language must be English or German.",
        AccountProblem.PasswordTooShort => $"The password needs at least {AccountService.MinPasswordLength} characters. A few words in a row make a good one.",
        AccountProblem.PasswordTooLong => $"The password may have at most {AccountService.MaxPasswordLength} characters.",
        AccountProblem.PasswordIsUsername => "The password must not be the username.",
        AccountProblem.WrongPassword => "Your current password is not right.",
        AccountProblem.NotFound => "There is no such account.",
        AccountProblem.NotAdmin => "Only admins manage accounts.",
        AccountProblem.OwnAccount => "You cannot disable your own account or take your own admin role; another admin can.",
        _ => "Refused.",
    };

    string Get<T>(T value) where T : struct, Enum => this[$"{typeof(T).Name}.{value}"];
}

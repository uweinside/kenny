using System.Text.RegularExpressions;
using Kenny.Core.Ai;
using Kenny.Core.Tags;

namespace Kenny.Core.Rules;

/// <summary>
/// Checks the model's proposal against the OCR text and the domain rules (OmNom <c>review</c> and,
/// for the status, <c>priority_checked</c> of a single complete pass). Every value needs a quotation
/// that the text confirms; values without one are held back with their reason. Which tags are manual or only
/// suggested comes from the tag definitions; OmNom's fixed list of tax and status tags is data there (decision 28).
/// </summary>
public static class Reviewer
{
    static readonly string[] MultiDocumentFields = ["Rechnungsnummer", "Rechnungsbetrag", "Vertragsnummer"];
    static readonly string[] CorrespondentFillers = ["gmbh", "company", "gesellschaft"];
    static readonly ReviewTarget[] BaseTargets = [ReviewTarget.Date, ReviewTarget.Correspondent, ReviewTarget.DocumentType];
    static readonly ReviewReason[] Conflicts = [ReviewReason.MultipleValues, ReviewReason.MultipleDocuments, ReviewReason.VehicleConflict];
    static readonly ReviewReason[] SoftCorrespondentOrType = [ReviewReason.NameOnlyInText, ReviewReason.TypeWithoutQuote];

    /// <summary>Titles in which the model says it could not read or identify the document (OmNom <c>UNREAD</c>).</summary>
    public static bool IsUnreadableTitle(string title) =>
        Text.IsMatch(title, @"unleserlich|unbekannt|nicht (?:bestimmbar|erkennbar|lesbar)", RegexOptions.IgnoreCase);

    /// <summary>True when the value is the first number after a customer number label in the text.</summary>
    public static bool CustomerLabelNearby(string value, string text)
    {
        var chars = Text.Flat(value);
        if (chars.Length == 0 || !chars.Any(char.IsDigit))
            return false;
        var number = @"(?<!\w)" + string.Join(@"[\s./-]*", chars.EnumerateRunes().Select(r => Text.Escape(r.ToString()))) + @"(?!\w)";
        return Text.IsMatch(Text.Norm(text), @"(?:kund\w*[\s.:/-]*(?:nr|nummer|no)\b|kundennummer|debitor\w*)[^\d]{0,80}?" + number);
    }

    public static ReviewResult Review(
        ModelReply reply,
        string ocrText,
        ArchiveContext context,
        TagCatalog tags,
        IReadOnlyList<TagDecision>? tagDecisions = null)
    {
        ArgumentNullException.ThrowIfNull(reply);
        ArgumentNullException.ThrowIfNull(ocrText);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tags);
        return new Run(reply, ocrText, context, tags, tagDecisions).Execute();
    }

    sealed class Run(
        ModelReply reply,
        string body,
        ArchiveContext context,
        TagCatalog tags,
        IReadOnlyList<TagDecision>? tagDecisions)
    {
        readonly OrderedDictionary<string, string> _values = new(StringComparer.Ordinal);
        readonly Dictionary<string, ReviewTarget> _targets = new(StringComparer.Ordinal);
        readonly List<ValueCheck> _checks = [];
        readonly List<ReviewNote> _notes = [];
        readonly Dictionary<string, HashSet<string>> _distinct = new(StringComparer.Ordinal);
        bool _multi;
        bool _wire;

        public ReviewResult Execute()
        {
            var type = reply.DocumentType;
            _wire = type is "Überweisungsauftrag" or "Zahlungsbeleg";
            var invoices = type is "Rechnung" or "Kassenbeleg";

            foreach (var f in reply.Fields.Where(f => f.ValueForComparison is not null))
                Distinct(Text.Clean(f.Name)).Add(Text.Norm(f.ValueForComparison));
            _multi = MultiDocumentFields.Any(n => Distinct(n).Count > 1);

            Add(ReviewTarget.Date, reply.Date, reply.DateQuote);
            Add(ReviewTarget.Correspondent, reply.Correspondent, reply.CorrespondentQuote);
            Add(ReviewTarget.DocumentType, reply.DocumentType, reply.TypeQuote, ok: type is not null && DocumentTypes.All.Contains(type));

            foreach (var f in reply.Fields)
            {
                var n = Text.Clean(f.Name);
                var dest = n;
                ReviewReason? reason = null;
                if (n == "Rechnungsbetrag" && _wire)
                    dest = "Zahlungsbetrag";
                else if (n is "Rechnungsbetrag" or "Rechnungsnummer" or "Umsatzsteuerbetrag" && !invoices)
                    reason = ReviewReason.NotAnInvoice;
                if (n == "Fälligkeitsdatum" && Text.Norm(body + " " + reply.Title).Contains("selbstablesung", StringComparison.Ordinal))
                    dest = "Ablesefrist";
                Add(ReviewTarget.Field(n), f.Value, f.Quote, context.HasCustomField(n), reason, ReviewTarget.Field(dest));
            }

            if (tagDecisions is null)
                ReviewMetadataTags();
            else
                ReviewTags(tagDecisions);

            var title = reply.Title;
            var normTitle = Text.Norm(title);
            if (Text.IsMatch(title, @"\b(?:rechnung|depot|kunde|vertrag|auftrag)(?:s?(?:nummer|nr))?[ .:#-]*\d{4,}", RegexOptions.IgnoreCase)
                || _distinct.Where(p => p.Key.EndsWith("nummer", StringComparison.Ordinal))
                    .SelectMany(p => p.Value).Any(v => Text.Length(v) >= 4 && normTitle.Contains(v, StringComparison.Ordinal)))
                _notes.Add(new ReviewNote(ReviewNoteKind.TitleHasDocumentNumber));

            foreach (var target in BaseTargets)
            {
                if (!_values.ContainsKey(target.Key))
                    _notes.Add(new ReviewNote(ReviewNoteKind.Missing, target));
            }
            if (reply.Uncertain.Length > 0)
                _notes.Add(new ReviewNote(ReviewNoteKind.Uncertain, Text: Text.Clean(reply.Uncertain)));

            var unreadable = IsUnreadableTitle(title);
            var decision = Text.Clean(reply.Decision);
            return new ReviewResult(
                Proposed(),
                _checks,
                _notes.Distinct().ToList(),
                unreadable ? ReviewStatus.NeedsReview : Status(decision),
                decision.Length > 0 ? decision : null,
                unreadable);
        }

        void ReviewMetadataTags()
        {
            var tagNames = reply.Tags.Select(t => Text.Clean(t.Name)).ToHashSet(StringComparer.Ordinal);
            foreach (var t in reply.Tags)
            {
                var raw = Text.Clean(t.Name);
                var name = raw;
                var withoutPrefix = raw.StartsWith("Haushalt ", StringComparison.Ordinal) ? raw["Haushalt ".Length..] : raw;
                if (context.Households.Any(h => h.Name == withoutPrefix))
                    name = withoutPrefix;
                var quote = t.Quote;
                ReviewReason? reason = null;
                // A name that still carries the year placeholder is no tag; the last branch below refuses it, as OmNom does.
                var definition = name.Contains(TagDefinition.YearPlaceholder, StringComparison.Ordinal) ? null : tags.Find(name);
                var ok = definition is not null || EntityTag(name) || Text.FullMatch(name, @"Nebenkosten (19|20)\d\d").Success;
                // kenny: the tag's mode replaces OmNom's fixed list of tax and status tags.
                if (definition?.Mode == TagMode.Manual)
                {
                    reason = ReviewReason.ManualOnly;
                    ok = true;
                }
                else if (name == "Nachlass" && !Text.IsMatch(Text.Norm(quote), "nachlass|todes|verstorben|erbfall|erbschein|erbschaft|testament|ableben"))
                    reason = ReviewReason.InheritanceNotEvidenced;
                else if (name is "Rechnung" or "Urkunde" && name != _values.GetValueOrDefault("Typ"))
                    reason = ReviewReason.TypeMismatch;
                else if (VehicleConflict(name, tagNames))
                    reason = ReviewReason.VehicleConflict;
                else if (name.Contains("JJJJ", StringComparison.Ordinal))
                    ok = false;
                Add(ReviewTarget.Tag(raw), name, quote, ok, reason, ReviewTarget.Tag(name), definition?.Mode == TagMode.Suggest);
            }
        }

        void ReviewTags(IReadOnlyList<TagDecision> decisions)
        {
            var tagNames = decisions.Select(decision => Text.Clean(decision.Name)).ToHashSet(StringComparer.Ordinal);
            foreach (var decision in decisions)
            {
                var name = Text.Clean(decision.Name);
                var definition = tags.Find(name);
                var reason = decision.Reason;
                if (definition is null || definition.Mode == TagMode.Manual)
                    continue;
                if (name == "Nachlass" && !Text.IsMatch(Text.Norm(decision.Quote), "nachlass|todes|verstorben|erbfall|erbschein|erbschaft|testament|ableben"))
                    reason = ReviewReason.InheritanceNotEvidenced;
                else if (name is "Rechnung" or "Urkunde" && name != _values.GetValueOrDefault("Typ"))
                    reason = ReviewReason.TypeMismatch;
                else if (VehicleConflict(name, tagNames))
                    reason = ReviewReason.VehicleConflict;
                var heldBack = reason is not null;
                if (heldBack)
                {
                    var checkReason = reason!.Value;
                    _notes.Add(new ReviewNote(ReviewNoteKind.Value, ReviewTarget.Tag(name), checkReason));
                    _checks.Add(new ValueCheck(
                        ReviewTarget.Tag(name), name, decision.Quote, decision.Evidence, ReviewTarget.Tag(name),
                        ValueGrade.HeldBack, checkReason, decision.Detail, decision.Signals, decision.Verdict));
                }
                else if (decision.Grade == ValueGrade.HeldBack)
                {
                    _notes.Add(new ReviewNote(ReviewNoteKind.Value, ReviewTarget.Tag(name), decision.Reason));
                    _checks.Add(new ValueCheck(
                        ReviewTarget.Tag(name), name, decision.Quote, decision.Evidence, ReviewTarget.Tag(name),
                        decision.Grade, decision.Reason, decision.Detail, decision.Signals, decision.Verdict));
                }
                else
                {
                    Store(ReviewTarget.Tag(name), name);
                    _checks.Add(new ValueCheck(
                        ReviewTarget.Tag(name), name, decision.Quote, decision.Evidence, ReviewTarget.Tag(name),
                        ValueGrade.Review, null, decision.Detail, decision.Signals, decision.Verdict));
                }
            }
        }

        void Add(
            ReviewTarget label,
            string? value,
            string? quote,
            bool ok = true,
            ReviewReason? reason = null,
            ReviewTarget? target = null,
            bool suggestOnly = false)
        {
            if (value is null || Text.Clean(value).Length == 0)
                return;
            value = Text.Clean(value);
            var q = Text.Clean(quote);
            var destTarget = target ?? label;
            var name = label.Key;
            var dest = destTarget.Key;
            var state = Evidence.Grade(q, body);
            ReviewReason? soft = null;

            if (!ok)
                reason = ReviewReason.OutsideRules;
            if (Distinct(name).Count > 1)
                reason = ReviewReason.MultipleValues;
            else if (_multi && context.HasCustomField(name))
                reason = ReviewReason.MultipleDocuments;

            if (label.Kind == TargetKind.Correspondent)
            {
                var normValue = Text.Norm(value);
                var flatQuote = Text.Flat(q);
                if (context.OwnNames.Select(Text.Norm).Any(n => normValue.Contains(n, StringComparison.Ordinal)))
                    reason = ReviewReason.OwnSide;
                else if (!Text.Words(value).Any(w => !CorrespondentFillers.Contains(Text.Norm(w)) && Text.Length(w) >= 4 && flatQuote.Contains(Text.Flat(w), StringComparison.Ordinal)))
                    reason = ReviewReason.CheckIssuer;
            }

            var kind = context.CustomFieldKind(dest);
            if (destTarget.Kind == TargetKind.Date || kind == "Datum")
            {
                var date = Dates.ParseIso(value);
                if (date is null)
                    reason = ReviewReason.DateFormat;
                else
                {
                    var isPeriod = dest.StartsWith("Abrechnungszeitraum", StringComparison.Ordinal);
                    var period = isPeriod && !Dates.Matches(date.Value, q)
                        ? Dates.MatchesPeriod(date.Value, q, dest.EndsWith("bis", StringComparison.Ordinal))
                        : PeriodMatch.None;
                    if (period == PeriodMatch.Derived)
                        soft = ReviewReason.PeriodDerived;
                    if (period == PeriodMatch.None && !Dates.Matches(date.Value, q))
                        reason = ReviewReason.CheckDateReference;
                    else if (isPeriod && Text.IsMatch(Text.Norm(q), @"\b(per|stichtag|bestand zum)\b"))
                        reason = ReviewReason.CutOffInsteadOfPeriod;
                }
            }

            if (kind is not null)
            {
                if (kind == "Geldbetrag")
                {
                    static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());
                    if (Digits(value).Length < 3 || !Digits(q).Contains(Digits(value), StringComparison.Ordinal))
                        reason = ReviewReason.CheckAmount;
                }
                if (dest.EndsWith("nummer", StringComparison.Ordinal) || dest == "Fahrzeugkennzeichen")
                {
                    var flatValue = Text.Flat(value);
                    if (flatValue.Length == 0 || !Text.Flat(q).Contains(flatValue, StringComparison.Ordinal))
                        reason = ReviewReason.CheckNumber;
                }
                if (dest == "Kundennummer" && (value.StartsWith('+') || !Text.Norm(q).Contains("kund", StringComparison.Ordinal)))
                {
                    if (!value.StartsWith('+') && CustomerLabelNearby(value, body))
                        soft = ReviewReason.LabelOnlyInText;
                    else
                        reason = ReviewReason.NoClearCustomerNumber;
                }
                if (dest == "Produkt / Gegenstand" && (_wire || Text.IsMatch(Text.Norm(value), @"\b(bank|vb|iban|bic|sparkasse)\b")))
                    reason = ReviewReason.NoProductReference;
                if (dest == "Vertragsnummer" && Text.Norm(q).Contains("depot", StringComparison.Ordinal))
                    reason = ReviewReason.CheckDepotNumber;
                if (dest == "Zahlungsdatum" && !Text.Norm(q).Contains("zahl", StringComparison.Ordinal))
                    reason = ReviewReason.CheckPaymentDate;
            }

            if (reason is null && state == EvidenceGrade.Open)
                reason = ReviewReason.NoTextMatch;
            // A weak quotation alone does not hide these values; they are shown for review.
            var weak = reason is null ? soft : null;
            if (label.Kind == TargetKind.Correspondent && reason is ReviewReason.CheckIssuer or ReviewReason.NoTextMatch && Partners.NameInText(value, body))
                weak = ReviewReason.NameOnlyInText;
            if (label.Kind == TargetKind.DocumentType && reason == ReviewReason.NoTextMatch)
                weak = ReviewReason.TypeWithoutQuote;
            // A value that passed every check is still only offered when its tag is in suggest mode.
            if (suggestOnly && reason is null && weak is null)
                reason = ReviewReason.SuggestOnly;

            ValueGrade grade;
            if (weak is not null)
            {
                _notes.Add(new ReviewNote(ReviewNoteKind.Value, destTarget, weak));
                grade = ValueGrade.Review;
                reason = weak;
                Store(destTarget, value);
            }
            else if (reason is not null)
            {
                grade = reason == ReviewReason.ManualOnly ? ValueGrade.Manual : ValueGrade.HeldBack;
                _notes.Add(new ReviewNote(ReviewNoteKind.Value, destTarget, reason));
            }
            else
            {
                grade = state != EvidenceGrade.Verbatim || dest is "Zahlungsbetrag" or "Ablesefrist" or "Produkt / Gegenstand" || destTarget.Kind == TargetKind.Tag
                    ? ValueGrade.Review
                    : ValueGrade.TextMatch;
                if (destTarget.Kind == TargetKind.Correspondent)
                {
                    // kenny: configured spellings replace OmNom's hard-coded one.
                    var spelling = context.CorrespondentSpellings.FirstOrDefault(s => Text.Norm(value).StartsWith(Text.Norm(s.Prefix), StringComparison.Ordinal));
                    if (spelling is not null)
                        value = spelling.Canonical;
                }
                Store(destTarget, value);
            }
            _checks.Add(new ValueCheck(label, Text.Clean(value), q, state, destTarget, grade, reason));
        }

        void Store(ReviewTarget target, string value)
        {
            _values[target.Key] = value;
            _targets.TryAdd(target.Key, target);
        }

        HashSet<string> Distinct(string name)
        {
            if (!_distinct.TryGetValue(name, out var set))
                _distinct[name] = set = new HashSet<string>(StringComparer.Ordinal);
            return set;
        }

        // The people, households, communities, properties and vehicles of the context are tags without a definition.
        bool EntityTag(string name) =>
            context.Persons.Contains(name) || context.Households.Any(h => h.Name == name)
            || context.Communities.Contains(name) || context.Properties.Any(p => p.Name == name) || context.Vehicles.Any(v => v.Name == name);

        // kenny: configured pairs of vehicles that exclude each other replace OmNom's hard-coded pair.
        bool VehicleConflict(string name, HashSet<string> tagNames)
        {
            var flatBody = Text.Flat(body);
            foreach (var pair in context.VehicleConflicts.Where(p => p.Contains(name)))
            {
                foreach (var other in pair.Where(o => o != name))
                {
                    if (tagNames.Contains(other))
                        return true;
                    var plate = context.Vehicles.FirstOrDefault(v => v.Name == other)?.Plate;
                    if (!string.IsNullOrEmpty(plate) && flatBody.Contains(Text.Flat(plate), StringComparison.Ordinal))
                        return true;
                }
            }
            return false;
        }

        ReviewStatus Status(string decision)
        {
            var reasons = _checks.Select(c => c.Reason).OfType<ReviewReason>().ToHashSet();
            var absent = reply.NotPresent.Select(Text.Norm).ToHashSet(StringComparer.Ordinal);
            var missing = BaseTargets
                .Where(t => !_values.ContainsKey(t.Key) && !absent.Contains(Text.Norm(t.Key))).ToList();
            if (missing.Any(t => t.Kind != TargetKind.Date) || decision.Length > 0 || reasons.Overlaps(Conflicts))
                return ReviewStatus.NeedsReview;
            if (missing.Count > 0 || reasons.Overlaps(SoftCorrespondentOrType))
                return ReviewStatus.QuickReview;
            return ReviewStatus.Proposal;
        }

        ProposedValues Proposed()
        {
            var fields = new List<KeyValuePair<string, string>>();
            var tags = new List<string>();
            foreach (var (key, value) in _values)
            {
                var target = _targets[key];
                if (target.Kind == TargetKind.Field)
                    fields.Add(new(key, value));
                else if (target.Kind == TargetKind.Tag)
                    tags.Add(value);
            }
            return new ProposedValues(
                _values.GetValueOrDefault("Datum"), _values.GetValueOrDefault("Korrespondent"), _values.GetValueOrDefault("Typ"), fields, tags);
        }
    }
}

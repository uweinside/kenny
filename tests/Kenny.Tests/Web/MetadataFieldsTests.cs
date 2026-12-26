using Bunit;
using Kenny.Core.Ai;
using Kenny.Core.Jobs;
using Kenny.Core.Rules;
using Kenny.Core.Tags;
using Kenny.Web.Components.Review;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Kenny.Tests.Web;

public sealed class MetadataFieldsTests : BunitContext
{
    public MetadataFieldsTests()
    {
        Services.AddKennyLocalization();
        Services.AddSingleton(new Kenny.Web.DateDisplay(
            new FixedMonitor(new Kenny.Core.Configuration.KennyOptions()), TimeProvider.System));
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void Date_fields_show_the_display_format_and_store_iso()
    {
        var draft = new ReviewDraft
        {
            Title = "Synthetic",
            Fields = [new() { Name = "From", Value = "2026-05-03" }],
        };

        var editor = Render<MetadataFields>(p => p.Add(c => c.Draft, draft).Add(c => c.FieldHint, _ => "YYYY-MM-DD"));
        var input = editor.Find("#field-0");

        Assert.Equal("03.05.2026", input.GetAttribute("value"));

        input.Change("04.05.2026");

        Assert.Equal("2026-05-04", draft.Fields[0].Value);
    }

    [Fact]
    public void Empty_fields_are_hidden_but_zero_false_and_held_back_values_remain_visible()
    {
        var draft = new ReviewDraft
        {
            Title = "Synthetic",
            Fields =
            [
                new() { Name = "Amount", Value = "0" },
                new() { Name = "Flag", Value = "false" },
                new() { Name = "Empty" },
                new() { Name = "Suggested" },
            ],
        };
        var target = ReviewTarget.Field("Suggested");
        var suggestion = new ValueCheck(target, "example", "", EvidenceGrade.Open, target, ValueGrade.HeldBack, null);
        IEnumerable<ValueCheck> HeldBack(TargetKind kind, string? name) =>
            kind == TargetKind.Field && name == "Suggested" ? [suggestion] : [];

        var editor = Render<MetadataFields>(p => p.Add(c => c.Draft, draft).Add(c => c.HeldBackFor, HeldBack));

        Assert.NotEmpty(editor.FindAll("#title, #date, #correspondent, #tag, #summary"));
        Assert.Equal(5, editor.FindAll("#title, #date, #correspondent, #tag, #summary").Count);
        Assert.Empty(editor.FindAll("#type, #field-2"));
        Assert.Equal("0", editor.Find("#field-0").GetAttribute("value"));
        Assert.Equal("false", editor.Find("#field-1").GetAttribute("value"));
        Assert.NotEmpty(editor.FindAll("#field-3"));
        Assert.Contains("Checks held back:", editor.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Add_field_filters_available_fields_and_removal_clears_the_value()
    {
        var draft = new ReviewDraft { Fields = [new() { Name = "Invoice number" }, new() { Name = "Amount" }] };
        var changes = 0;
        var editor = Render<MetadataFields>(p => p.Add(c => c.Draft, draft)
            .Add(c => c.ImmediateChanges, true)
            .Add(c => c.Changed, EventCallback.Factory.Create(this, () => changes++)));

        editor.FindAll("button").Single(b => b.TextContent.Trim() == "+ Add field").Click();
        editor.Find("#field-search").Input("invoice");
        Assert.Single(editor.FindAll("button"), b => b.TextContent == "Invoice number");
        Assert.DoesNotContain("Document type</button>", editor.Markup, StringComparison.Ordinal);
        editor.FindAll("button").Single(b => b.TextContent == "Invoice number").Click();
        editor.Find("#field-0").Input("123");
        editor.Find("button[aria-label='Remove Invoice number']").Click();

        Assert.Equal("", draft.Fields[0].Value);
        Assert.Empty(editor.FindAll("#field-0"));
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Pending_tag_is_committed_once_and_title_counter_appears_near_limit()
    {
        var draft = new ReviewDraft { Title = new string('a', 110) };
        var editor = Render<MetadataFields>(p => p.Add(c => c.Draft, draft).Add(c => c.ImmediateChanges, true));

        Assert.DoesNotContain("/ 128", editor.Markup, StringComparison.Ordinal);
        editor.Find("#title").Input(new string('a', 111));
        Assert.Contains("111 / 128", editor.Markup, StringComparison.Ordinal);
        editor.Find("#tag").Input(" Synthetic ");
        await editor.InvokeAsync(() => editor.Instance.CommitPendingTagAsync());
        await editor.InvokeAsync(() => editor.Instance.CommitPendingTagAsync());
        Assert.Equal(["Synthetic"], draft.Tags);
    }

    [Fact]
    public void Inbox_edit_keeps_the_draft_unchanged_until_the_field_commits()
    {
        var draft = new ReviewDraft { Title = "Original" };
        var changes = 0;
        var editor = Render<MetadataFields>(p => p.Add(c => c.Draft, draft)
            .Add(c => c.Changed, EventCallback.Factory.Create(this, () => changes++)));

        editor.Find("#title").Input(new string('a', 111));
        Assert.Equal("Original", draft.Title);
        Assert.Contains("111 / 128", editor.Markup, StringComparison.Ordinal);
        editor.Find("#title").Change("Edited");
        Assert.Equal("Edited", draft.Title);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void Filled_and_suggested_tags_show_their_independent_signals()
    {
        var draft = new ReviewDraft { Title = "Synthetic", Tags = ["Family"] };
        var target = ReviewTarget.Tag("Family");
        var filled = new ValueCheck(
            target, "Family", "Erika Muster", EvidenceGrade.Verbatim, target, ValueGrade.Review, null,
            "Erika is the recipient.", [TagSignal.Model, TagSignal.Text], TaggingVerdictKind.Yes);
        var suggested = filled with
        {
            Grade = ValueGrade.HeldBack,
            Reason = ReviewReason.ModelDisagrees,
            Signals = [TagSignal.Text],
            Detail = "Another person is meant.",
            Verdict = TaggingVerdictKind.No,
            Value = "Garage",
            Target = ReviewTarget.Tag("Garage"),
        };
        IEnumerable<ValueCheck> Checks(string name) => name == "Family" ? [filled] : [];
        IEnumerable<ValueCheck> HeldBack(TargetKind kind, string? name) =>
            kind == TargetKind.Tag ? [suggested] : [];

        var editor = Render<MetadataFields>(p => p.Add(c => c.Draft, draft)
            .Add(c => c.TagChecks, Checks)
            .Add(c => c.HeldBackFor, HeldBack));
        Assert.Empty(editor.FindAll("#tag-why"));

        editor.Find("button[aria-label='Why Family?']").Click();
        Assert.Contains("Signals: tagging rule, text match.", editor.Find("#tag-why").TextContent, StringComparison.Ordinal);
        Assert.Contains("AI: Erika is the recipient.", editor.Find("#tag-why").TextContent, StringComparison.Ordinal);

        editor.Find("button[aria-label='Why Garage?']").Click();
        Assert.Contains("AI says no: Another person is meant.", editor.Find("#tag-why").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_suggested_tag_is_added_or_dismissed_and_then_gone()
    {
        var draft = new ReviewDraft { Title = "Synthetic" };
        ValueCheck Suggestion(string name) => new(
            ReviewTarget.Tag(name), name, "", EvidenceGrade.Verbatim, ReviewTarget.Tag(name), ValueGrade.HeldBack, ReviewReason.OneTagSignal);
        IEnumerable<ValueCheck> HeldBack(TargetKind kind, string? name) =>
            kind == TargetKind.Tag ? [Suggestion("Home"), Suggestion("Pets"), Suggestion("Travel"), Suggestion("Work")] : [];
        var saved = 0;
        var editor = Render<MetadataFields>(p => p.Add(c => c.Draft, draft)
            .Add(c => c.HeldBackFor, HeldBack)
            .Add(c => c.UseSuggestion, check => draft.Tags.Add(check.Value))
            .Add(c => c.Changed, () => saved++));

        await editor.Find("button[aria-label='Add suggested tag Home']").ClickAsync(new());
        await editor.Find("button[aria-label='Dismiss suggested tag Pets']").ClickAsync(new());
        await editor.Find("button[aria-label='Add suggested tag Travel']").KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Delete" });

        Assert.Equal(["Home"], draft.Tags);
        Assert.Equal(["Pets", "Travel"], draft.RejectedTags);
        Assert.Equal(2, saved);
        Assert.Equal("Work", Assert.Single(editor.FindAll("[data-suggestion]")).GetAttribute("data-suggestion"));
        Assert.Empty(editor.FindAll("#add-all-tags"));

    }

    static readonly string[] Types = ["Rechnung", "Sonstiges", "Vertrag"];

    IRenderedComponent<MetadataFields> RenderType(ReviewDraft draft, bool immediate, List<string> saves,
        Func<TargetKind, string?, IEnumerable<ValueCheck>>? heldBack = null) =>
        Render<MetadataFields>(p => p.Add(c => c.Draft, draft)
            .Add(c => c.DocumentTypes, Types)
            .Add(c => c.ImmediateChanges, immediate)
            .Add(c => c.HeldBackFor, heldBack)
            .Add(c => c.UseSuggestion, check => draft.DocumentType = check.Value)
            .Add(c => c.Changed, () => saves.Add(draft.DocumentType)));

    static string[] Options(IRenderedComponent<MetadataFields> editor) =>
        [.. editor.FindAll("#type option").Select(o => o.GetAttribute("value") ?? "")];

    static string OtherValue(IRenderedComponent<MetadataFields> editor) =>
        editor.Find("#type option[data-other-type]").GetAttribute("value") ?? "";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_set_document_type_still_offers_every_type_and_a_choice_is_saved_once(bool immediate)
    {
        var draft = new ReviewDraft { DocumentType = "Sonstiges" };
        var saves = new List<string>();
        var editor = RenderType(draft, immediate, saves);

        Assert.Equal(["", .. Types, OtherValue(editor)], Options(editor));
        Assert.Equal("Sonstiges", editor.Find("#type").GetAttribute("value"));
        Assert.Equal("Other type…", editor.Find("#type option[data-other-type]").TextContent);

        editor.Find("#type").Change("Rechnung");

        Assert.Equal("Rechnung", draft.DocumentType);
        Assert.Equal(["Rechnung"], saves);
        Assert.Equal("Rechnung", editor.Find("#type").GetAttribute("value"));
    }

    [Fact]
    public void A_document_type_outside_the_list_stays_selected()
    {
        var draft = new ReviewDraft { DocumentType = "Angebot" };
        var saves = new List<string>();
        var editor = RenderType(draft, true, saves);

        Assert.Equal(["", .. Types, "Angebot", OtherValue(editor)], Options(editor));
        Assert.Equal("Angebot", editor.Find("#type").GetAttribute("value"));
        Assert.Equal("Angebot", draft.DocumentType);
        Assert.Empty(saves);

        editor.FindAll("button").Single(b => b.TextContent.Trim() == "Remove").Click();
        Assert.Equal("", draft.DocumentType);
        Assert.Empty(editor.FindAll("#type"));
        Assert.Equal([""], saves);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Other_type_keeps_the_current_type_until_a_name_is_typed(bool immediate)
    {
        var draft = new ReviewDraft { DocumentType = "Sonstiges" };
        var saves = new List<string>();
        var editor = RenderType(draft, immediate, saves);

        Assert.Empty(editor.FindAll("#type-other"));
        editor.Find("#type").Change(OtherValue(editor));

        Assert.Equal("Sonstiges", draft.DocumentType);
        Assert.Empty(saves);
        Assert.Equal("", editor.Find("#type-other").GetAttribute("value"));
        Assert.Equal("Name of the other type", editor.Find("label[for='type-other']").TextContent);

        editor.Find("#type-other").Input("Angebot");
        Assert.Equal(immediate ? "Angebot" : "Sonstiges", draft.DocumentType);
        editor.Find("#type-other").Change("Angebot");

        Assert.Equal("Angebot", draft.DocumentType);
        Assert.Equal(["Angebot"], saves);
        Assert.Equal(OtherValue(editor), editor.Find("#type").GetAttribute("value"));
    }

    [Fact]
    public void Reopening_the_same_type_or_removing_an_empty_one_is_no_change_and_the_select_reports_the_draft_value()
    {
        var draft = new ReviewDraft { DocumentType = "Sonstiges" };
        var saves = new List<string>();
        var editor = RenderType(draft, false, saves);

        editor.Find("#type").Change(OtherValue(editor));
        Assert.Equal("Sonstiges", editor.Find("#type").GetAttribute("data-current"));
        editor.Find("#type").Change("Sonstiges");
        Assert.Empty(saves);

        editor.Find("#type").Change("");
        Assert.Equal("", editor.Find("#type").GetAttribute("data-current"));
        editor.Find("#type").Change(OtherValue(editor));
        Assert.Equal("", editor.Find("#type").GetAttribute("data-current"));
        editor.FindAll("button").Single(b => b.TextContent.Trim() == "Remove").Click();

        Assert.Equal("", draft.DocumentType);
        Assert.Equal([""], saves);
    }

    [Fact]
    public void Other_type_closes_for_a_taken_suggestion_and_for_another_draft()
    {
        var draft = new ReviewDraft { DocumentType = "Sonstiges" };
        var suggestion = new ValueCheck(ReviewTarget.DocumentType, "Vertrag", "", EvidenceGrade.Open,
            ReviewTarget.DocumentType, ValueGrade.HeldBack, null);
        IEnumerable<ValueCheck> HeldBack(TargetKind kind, string? name) => kind == TargetKind.DocumentType ? [suggestion] : [];
        var saves = new List<string>();
        var editor = RenderType(draft, true, saves, HeldBack);

        editor.Find("#type").Change(OtherValue(editor));
        editor.FindAll("button").Single(b => b.TextContent.Trim() == "Use").Click();

        Assert.Equal("Vertrag", draft.DocumentType);
        Assert.Empty(editor.FindAll("#type-other"));
        Assert.Equal("Vertrag", editor.Find("#type").GetAttribute("value"));

        editor.Find("#type").Change(OtherValue(editor));
        editor.Render(p => p.Add(c => c.Draft, new ReviewDraft { DocumentType = "Rechnung" }));

        Assert.Empty(editor.FindAll("#type-other"));
        Assert.Equal("Rechnung", editor.Find("#type").GetAttribute("value"));
        Assert.DoesNotContain(OtherValue(editor), saves);
    }
}

sealed class FixedMonitor(Kenny.Core.Configuration.KennyOptions value) : Microsoft.Extensions.Options.IOptionsMonitor<Kenny.Core.Configuration.KennyOptions>
{
    public Kenny.Core.Configuration.KennyOptions CurrentValue => value;
    public Kenny.Core.Configuration.KennyOptions Get(string? name) => value;
    public IDisposable? OnChange(Action<Kenny.Core.Configuration.KennyOptions, string?> listener) => null;
}

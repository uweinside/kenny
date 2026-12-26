using Bunit;
using Kenny.Core.Jobs;
using Kenny.Web.Components.Review;
using Microsoft.AspNetCore.Components;

namespace Kenny.Tests.Web;

public sealed class ReviewQueueBarTests : BunitContext
{
    readonly List<string> _raised = [];

    public ReviewQueueBarTests()
    {
        Services.AddKennyLocalization();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    IRenderedComponent<ReviewQueueBar> Render(ReviewQueuePosition position, bool inReview = true, bool busy = false) =>
        Render<ReviewQueueBar>(p => p
            .Add(b => b.Position, position)
            .Add(b => b.InReview, inReview)
            .Add(b => b.Busy, busy)
            .Add(b => b.OnAcceptNext, EventCallback.Factory.Create(this, () => _raised.Add("accept-next")))
            .Add(b => b.OnNext, EventCallback.Factory.Create(this, () => _raised.Add("next")))
            .Add(b => b.OnSave, EventCallback.Factory.Create(this, () => _raised.Add("save"))));

    [Fact]
    public async Task Save_shortcut_flushes_only_in_an_active_review()
    {
        var bar = Render(new ReviewQueuePosition(1, 2, "next-job", 0));
        await bar.InvokeAsync(() => bar.Instance.Shortcut("save"));
        Assert.Equal(["save"], _raised);

        _raised.Clear();
        var outsideReview = Render(new ReviewQueuePosition(null, 1, "next-job", 0), inReview: false);
        await outsideReview.InvokeAsync(() => outsideReview.Instance.Shortcut("save"));
        Assert.Empty(_raised);
    }

    [Fact]
    public async Task Ctrl_Enter_accepts_and_moves_on_and_Alt_N_skips_in_review()
    {
        var bar = Render(new ReviewQueuePosition(1, 2, "next-job", 0));

        await bar.InvokeAsync(() => bar.Instance.Shortcut("accept-next"));
        await bar.InvokeAsync(() => bar.Instance.Shortcut("next"));

        Assert.Equal(["accept-next", "next"], _raised);
        Assert.Contains("Review 1 of 2", bar.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shortcuts_are_ignored_while_the_page_is_busy_committing()
    {
        var bar = Render(new ReviewQueuePosition(1, 2, "next-job", 0), busy: true);

        await bar.InvokeAsync(() => bar.Instance.Shortcut("accept-next"));
        await bar.InvokeAsync(() => bar.Instance.Shortcut("next"));

        Assert.Empty(_raised);
        Assert.True(bar.Find("button[aria-keyshortcuts='Alt+N']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Accept_shortcut_does_nothing_outside_a_review_and_Alt_N_resumes_the_next_review()
    {
        var bar = Render(new ReviewQueuePosition(null, 1, "next-job", 2), inReview: false);

        await bar.InvokeAsync(() => bar.Instance.Shortcut("accept-next"));
        bar.Find("button").Click();

        Assert.Equal(["next"], _raised);
        Assert.Contains("1 ready for review", bar.Markup, StringComparison.Ordinal);
        Assert.Contains("2 jobs need recovery", bar.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Skip_is_disabled_when_no_other_review_is_waiting()
    {
        var bar = Render(new ReviewQueuePosition(1, 1, null, 0));

        await bar.InvokeAsync(() => bar.Instance.Shortcut("next"));

        Assert.Empty(_raised);
        Assert.True(bar.Find("button[aria-keyshortcuts='Alt+N']").HasAttribute("disabled"));
    }

    [Fact]
    public void Keyboard_module_is_registered_once_rendered()
    {
        Render(new ReviewQueuePosition(1, 2, "next-job", 0));

        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "import"
            && i.Arguments.OfType<string>().Any(a => a.Contains("ReviewQueueBar.razor", StringComparison.Ordinal)));
    }
}

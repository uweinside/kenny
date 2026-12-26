let previewOrigin = null;
let previewOpen = false;

document.addEventListener("keydown", event => {
    const explorer = document.querySelector(".research-explorer");
    if (!explorer || event.defaultPrevented || event.isComposing) return;

    if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === "k" &&
        !explorer.querySelector(".research-modal")) {
        event.preventDefault();
        document.querySelector("#research-search")?.focus();
    } else if (event.key === "Escape") {
        const close = explorer.querySelector("[data-research-close]");
        if (close) {
            event.preventDefault();
            close.click();
        }
    } else if (event.key === " " && !event.repeat && !event.ctrlKey && !event.metaKey && !event.altKey && !event.shiftKey &&
        event.target instanceof Element && event.target.matches("[data-research-document]")) {
        const preview = event.target.closest("article")?.querySelector("[data-research-preview]");
        if (preview) {
            event.preventDefault();
            previewOrigin = event.target;
            preview.click();
        }
    } else if (event.key === "Tab") {
        const dialog = explorer.querySelector(".research-modal");
        if (!dialog) return;
        const controls = [...dialog.querySelectorAll("button:not(:disabled), a[href]")];
        if (controls.length && (event.shiftKey && document.activeElement === controls[0] ||
            !event.shiftKey && document.activeElement === controls[controls.length - 1])) {
            event.preventDefault();
            (event.shiftKey ? controls[controls.length - 1] : controls[0]).focus();
        }
    }
});

document.addEventListener("click", event => {
    if (!(event.target instanceof Element)) return;
    if (event.target.closest("[data-research-preview]")) {
        previewOrigin ??= document.activeElement;
        previewObserver.observe(document.body, { childList: true, subtree: true });
        queueMicrotask(syncPreview);
    }
    const option = event.target.closest("[data-research-select]");
    if (option?.closest(".research-explorer")) option.closest("details")?.removeAttribute("open");
});

function syncPreview() {
    const close = document.querySelector(".research-modal [data-research-close]");
    if (close && !previewOpen) {
        previewOpen = true;
        close.focus();
    } else if (!close && previewOpen) {
        previewOpen = false;
        previewObserver.disconnect();
        if (previewOrigin?.isConnected) previewOrigin.focus();
        previewOrigin = null;
    }
}

const previewObserver = new MutationObserver(syncPreview);

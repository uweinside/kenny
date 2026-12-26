// Keyboard shortcuts of the review queue (docs/design.md, "Review screen"): Ctrl+Enter (⌘+Enter) accepts and opens the
// next review, Alt+N skips to the next review or resumes it. One listener per page, registered by ReviewQueueBar.
let current;

export function shortcutFor(event) {
    if (event.isComposing || event.repeat)
        return null;
    if (event.key.toLowerCase() === 's' && (event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey)
        return 'save';
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey)
        return 'accept-next';
    if (event.code === 'KeyN' && event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey)
        return 'next';
    return null;
}

export function register(dotnet) {
    unregister();
    current = event => {
        const action = shortcutFor(event);
        if (!action || (action === 'save' && !document.querySelector('[data-review-editor]')))
            return;
        event.preventDefault();
        event.stopPropagation();
        commitFocusedField();
        dotnet.invokeMethodAsync('Shortcut', action);
    };
    document.addEventListener('keydown', current, true);
}

export function unregister() {
    if (current)
        document.removeEventListener('keydown', current, true);
    current = undefined;
}

// Blazor takes a field's value on its change event, which the browser fires only when the field loses focus. Leaving
// and re-entering the field sends a pending edit ahead of the shortcut, so the queue commits the draft on screen.
function commitFocusedField() {
    const field = document.activeElement;
    if (!(field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement || field instanceof HTMLSelectElement))
        return;
    field.blur();
    field.focus({ preventScroll: true });
}

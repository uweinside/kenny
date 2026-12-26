let current;
let dirty = false;
let previousNavigationSetting;

function beforeUnload(event) {
    if (!dirty)
        return;
    event.preventDefault();
    event.returnValue = '';
}

function markInput(event) {
    const field = event.target;
    if (!field.closest('[data-archive-editor]'))
        return;
    // Opening "Other type…" or choosing the draft's own type again changes nothing, and raises no Changed that would reset the flag.
    if (field.id === 'type' && (field.selectedOptions?.[0]?.hasAttribute('data-other-type') ||
        field.value === field.dataset.current))
        return;
    if (['title', 'date', 'correspondent', 'tag', 'summary', 'type', 'type-other'].includes(field.id) ||
        /^field-\d+$/.test(field.id))
        setDirty(true);
}

function markRemoval(event) {
    const button = event.target.closest('[data-archive-editor] [data-removes-value]');
    if (!button)
        return;
    const field = button.parentElement.parentElement.querySelector('input, select');
    const value = field instanceof HTMLSelectElement ? field.dataset.current : field?.value;
    if (button.dataset.removesValue === 'tag' || value?.trim())
        setDirty(true);
}

export function setDirty(value) {
    dirty = value;
    if (value)
        document.documentElement.setAttribute('data-enhance-nav', 'false');
    else if (previousNavigationSetting === null)
        document.documentElement.removeAttribute('data-enhance-nav');
    else if (previousNavigationSetting !== undefined)
        document.documentElement.setAttribute('data-enhance-nav', previousNavigationSetting);
}

export function register(dotnet) {
    unregister();
    previousNavigationSetting = document.documentElement.getAttribute('data-enhance-nav');
    document.addEventListener('input', markInput, true);
    document.addEventListener('click', markRemoval, true);
    window.addEventListener('beforeunload', beforeUnload);
    current = event => {
        if (event.isComposing || event.repeat || event.altKey || event.shiftKey ||
            !(event.ctrlKey || event.metaKey) || event.key.toLowerCase() !== 's' ||
            !document.querySelector('[data-archive-editor]'))
            return;
        event.preventDefault();
        const field = document.activeElement;
        if (field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement || field instanceof HTMLSelectElement) {
            field.blur();
            field.focus({ preventScroll: true });
        }
        dotnet.invokeMethodAsync('SaveShortcutAsync');
    };
    document.addEventListener('keydown', current, true);
}

export function unregister() {
    if (current)
        document.removeEventListener('keydown', current, true);
    document.removeEventListener('input', markInput, true);
    document.removeEventListener('click', markRemoval, true);
    window.removeEventListener('beforeunload', beforeUnload);
    setDirty(false);
    current = undefined;
    previousNavigationSetting = undefined;
}

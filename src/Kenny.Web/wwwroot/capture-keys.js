document.addEventListener("keydown", event => {
    if (event.defaultPrevented || event.repeat || event.isComposing ||
        event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) {
        return;
    }

    const target = event.target;
    if (target instanceof Element &&
        (target.closest("input, textarea, select, [contenteditable]") ||
            (event.key === " " && target.closest("button, a, [role='button']")))) {
        return;
    }

    const key = event.key === " " ? "space" : event.key.toLowerCase();
    if (!["space", "n", "r", "d"].includes(key)) {
        return;
    }

    const button = document.querySelector(`button[data-capture-key~="${key}"]:enabled`);
    if (button) {
        event.preventDefault();
        button.click();
    }
});

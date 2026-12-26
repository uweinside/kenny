const viewers = new WeakMap();

export function update(root) {
    const frame = root.querySelector('[data-page-frame]');
    if (!frame)
        return;
    const height = Math.max(160, Math.floor(window.innerHeight - Math.max(0, frame.getBoundingClientRect().top) - 28));
    const value = `${height}px`;
    if (root.style.getPropertyValue('--fit-page-height') !== value)
        root.style.setProperty('--fit-page-height', value);
}

export function register(root) {
    const refresh = () => update(root);
    const observer = new ResizeObserver(refresh);
    observer.observe(root);
    window.addEventListener('resize', refresh);
    window.addEventListener('scroll', refresh, true);
    viewers.set(root, { refresh, observer });
    update(root);
}

export function unregister(root) {
    const viewer = viewers.get(root);
    if (!viewer)
        return;
    viewer.observer.disconnect();
    window.removeEventListener('resize', viewer.refresh);
    window.removeEventListener('scroll', viewer.refresh, true);
    viewers.delete(root);
}

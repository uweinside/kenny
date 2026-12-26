// Waits between attempts after a failed piece. A server restart or a short network outage fits in here.
const pauses = [1, 2, 5, 10, 20, 30, 30, 60, 60, 60];
let current = null;

const warn = event => event.preventDefault();

/**
 * Sends the chosen file in pieces and returns "Complete", "Cancelled", "Connection" or the server's problem.
 * The server knows how much has arrived, so choosing the same file again continues where it stopped.
 */
export async function upload(input) {
    const file = input.files[0];
    if (!file || current)
        return 'Cancelled';
    const abort = current = new AbortController();
    window.addEventListener('beforeunload', warn);
    try {
        let state = await begin(file, abort.signal);
        let failures = 0;
        while (!state.problem && (state.retry || state.received < state.bytes)) {
            const next = state.retry ? state : await send(file, state, abort.signal);
            if (next.retry) {
                if (failures === pauses.length)
                    return 'Connection';
                await pause(pauses[failures++], abort.signal);
                state = await begin(file, abort.signal);
                continue;
            }
            failures = 0;
            state = next;
        }
        return state.problem ?? 'Complete';
    } catch (error) {
        if (error.name === 'AbortError')
            return 'Cancelled';
        // The file was moved, changed or cannot be read.
        return 'Unreadable';
    } finally {
        window.removeEventListener('beforeunload', warn);
        input.value = '';
        current = null;
    }
}

export function cancel() {
    current?.abort();
}

function begin(file, signal) {
    return request('transfer/uploads', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ fileName: file.name, bytes: file.size, lastModified: file.lastModified }),
        signal,
    });
}

async function send(file, state, signal) {
    // The browser streams the slice from disk; the script never holds it.
    const result = await request(`transfer/uploads/${state.id}?offset=${state.received}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/octet-stream' },
        body: file.slice(state.received, state.received + state.pieceBytes),
        signal,
    });
    // A file that disappeared looks like a lost connection. Reading a byte tells them apart: it throws.
    if (result.retry)
        await file.slice(state.received, state.received + 1).arrayBuffer();
    return result;
}

async function request(url, options) {
    options.headers.RequestVerificationToken = document.querySelector('[data-transfer] input[name=__RequestVerificationToken]')?.value ?? '';
    let response;
    try {
        response = await fetch(url, options);
    } catch (error) {
        if (error.name === 'AbortError')
            throw error;
        return { retry: true };
    }
    // An ended session leads to the sign-in page.
    if (response.redirected || response.status === 400 || response.status === 401 || response.status === 403)
        return { problem: 'Refused' };
    if (!response.ok && response.status !== 409)
        return { retry: true };
    try {
        return await response.json();
    } catch (error) {
        if (error.name === 'AbortError')
            throw error;
        // The connection broke in the middle of the answer.
        return { retry: true };
    }
}

function pause(seconds, signal) {
    return new Promise((resolve, reject) => {
        const timer = setTimeout(resolve, seconds * 1000);
        signal.addEventListener('abort', () => {
            clearTimeout(timer);
            reject(new DOMException('Cancelled', 'AbortError'));
        }, { once: true });
    });
}

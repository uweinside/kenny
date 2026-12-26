const initializedForms = new WeakMap();

function initializePdfIntake() {
    const form = document.querySelector("#pdf-intake");
    const zone = document.querySelector("#pdf-drop-zone");
    const list = document.querySelector("#pdf-intake-files");
    const about = document.querySelector("#pdf-intake-about");
    const results = document.querySelector("#pdf-intake-results");
    const progress = document.querySelector("#pdf-intake-progress");
    if (!form || !zone || !list || !about || !results || !progress)
        return;
    const renderExistingSelection = initializedForms.get(form);
    if (renderExistingSelection) {
        form.noValidate = true;
        const existingInput = form.querySelector("input[type=file]");
        if (existingInput)
            existingInput.required = false;
        renderExistingSelection();
        return;
    }
    const input = form.querySelector("input[type=file]");
    const button = form.querySelector("button[type=submit]");
    let files = [];
    let busy = false;

    initializedForms.set(form, renderSelection);
    form.noValidate = true;
    input.required = false;
    renderSelection();

    input.addEventListener("change", () => {
        files.push(...input.files);
        input.value = "";
        renderSelection();
    });

    zone.addEventListener("dragover", event => {
        if (!event.dataTransfer.types.includes("Files"))
            return;
        event.preventDefault();
        event.dataTransfer.dropEffect = busy ? "none" : "copy";
        if (!busy)
            zone.classList.add("pdf-drop-active");
    });
    zone.addEventListener("dragleave", event => {
        if (!zone.contains(event.relatedTarget))
            zone.classList.remove("pdf-drop-active");
    });
    zone.addEventListener("drop", event => {
        if (!event.dataTransfer.types.includes("Files"))
            return;
        event.preventDefault();
        zone.classList.remove("pdf-drop-active");
        if (!busy) {
            files.push(...event.dataTransfer.files);
            renderSelection();
        }
    });

    form.addEventListener("submit", async event => {
        event.preventDefault();
        if (busy || files.length === 0)
            return;
        busy = true;
        renderSelection();
        results.classList.add("hidden");
        results.replaceChildren();
        progress.textContent = form.dataset.uploading;
        progress.classList.remove("hidden");
        const submitted = [...files];
        try {
            const data = new FormData(form);
            data.delete("pdfs");
            for (const file of submitted)
                data.append("pdfs", file);
            const token = form.querySelector("[name=__RequestVerificationToken]").value;
            const response = await fetch(form.action, {
                method: "POST",
                body: data,
                headers: { "Accept": "application/json", "RequestVerificationToken": token }
            });
            if (!response.ok)
                throw new Error(`Upload failed (${response.status})`);
            const items = await response.json();
            if (!Array.isArray(items) || items.length !== submitted.length || items.some(item => !validResult(item)))
                throw new Error("Invalid upload response");
            showResults(items, results, form);
            files = submitted.filter((_, index) => items[index].problem);
        } catch {
            const alert = document.createElement("p");
            alert.className = "alert alert-problem";
            alert.setAttribute("role", "alert");
            alert.textContent = form.dataset.uploadFailed;
            results.append(alert);
            results.classList.remove("hidden");
        } finally {
            busy = false;
            progress.classList.add("hidden");
            progress.textContent = "";
            renderSelection();
        }
    });

    function renderSelection() {
        input.disabled = busy;
        button.disabled = busy;
        list.replaceChildren();
        list.hidden = files.length === 0;
        about.hidden = files.length === 0;
        files.forEach((file, index) => {
            const row = document.createElement("li");
            row.className = "flex items-center gap-3 text-sm";
            const name = document.createElement("span");
            name.className = "min-w-0 flex-1 break-all";
            name.textContent = file.name;
            const remove = document.createElement("button");
            remove.type = "button";
            remove.className = "cursor-pointer font-semibold text-lagoon-700";
            remove.textContent = form.dataset.remove;
            remove.setAttribute("aria-label", form.dataset.removeFile.replace("{0}", file.name));
            remove.disabled = busy;
            remove.addEventListener("click", () => {
                files.splice(index, 1);
                renderSelection();
            });
            row.append(name, remove);
            list.append(row);
        });
        button.hidden = files.length === 0;
    }
}

initializePdfIntake();
if (window.Blazor)
    window.Blazor.addEventListener("enhancedload", initializePdfIntake);

function validResult(item) {
    if (!item || typeof item.fileName !== "string")
        return false;
    return (typeof item.problem === "string" && item.problem.length > 0)
        || (item.problem === null && typeof item.jobId === "string" && item.jobId.length > 0
            && typeof item.exactDuplicate === "boolean");
}

function showResults(items, results, form) {
    const list = document.createElement("ul");
    list.className = "divide-y divide-cream-200";
    for (const item of items) {
        const row = document.createElement("li");
        row.className = "flex flex-wrap items-center gap-2 py-2 text-sm";
        const name = document.createElement("span");
        name.className = "font-semibold";
        name.textContent = item.fileName;
        row.append(name);
        if (item.problem) {
            const problem = document.createElement("span");
            problem.className = "badge";
            problem.textContent = problemText(item.problem, form);
            row.append(problem);
        } else {
            const message = document.createElement("span");
            message.textContent = item.exactDuplicate
                ? form.dataset.duplicateAdded
                : form.dataset.addedToInbox;
            const link = document.createElement("a");
            link.className = "ml-auto font-semibold";
            link.href = `jobs/${encodeURIComponent(item.jobId)}`;
            link.textContent = form.dataset.openDocument;
            row.append(message, link);
        }
        list.append(row);
    }
    results.append(list);
    results.classList.remove("hidden");
}

function problemText(problem, form) {
    const labels = {
        NoFile: form.dataset.problemNoFile,
        NotPdf: form.dataset.problemNotPdf,
        TooLarge: form.dataset.problemTooLarge,
        TooManyFiles: form.dataset.problemTooManyFiles,
        TooManyPages: form.dataset.problemTooManyPages,
        InvalidPdf: form.dataset.problemInvalidPdf,
        ToolMissing: form.dataset.problemToolMissing,
        Error: form.dataset.problemError
    };
    return labels[problem] ?? problem;
}

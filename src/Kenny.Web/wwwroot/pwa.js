let deferredPrompt;
const initialized = new WeakSet();

window.addEventListener("beforeinstallprompt", (event) => {
  event.preventDefault();
  deferredPrompt = event;
  showInstallActions();
});

window.addEventListener("appinstalled", () => {
  deferredPrompt = undefined;
  hideInstallActions();
});

function isStandalone() {
  return window.matchMedia("(display-mode: standalone)").matches || navigator.standalone === true;
}

function showInstallActions() {
  if (!isStandalone()) {
    document.querySelectorAll("[data-pwa-install]").forEach((button) => button.hidden = false);
  }
}

function hideInstallActions() {
  document.querySelectorAll("[data-pwa-install]").forEach((button) => button.hidden = true);
}

function initializeInstallActions() {
  document.querySelectorAll("[data-pwa-install-root]").forEach((root) => {
    if (initialized.has(root)) {
      return;
    }
    initialized.add(root);

    const button = root.querySelector("[data-pwa-install]");
    const instructions = root.querySelector("[data-pwa-instructions]");
    const ios = root.querySelector("[data-pwa-ios]");
    const generic = root.querySelector("[data-pwa-generic]");
    if (!button || !instructions || !ios || !generic) {
      return;
    }

    if (!window.isSecureContext || !("serviceWorker" in navigator) || isStandalone()) {
      button.hidden = true;
      return;
    }

    button.hidden = false;
    button.addEventListener("click", async () => {
      if (deferredPrompt) {
        const prompt = deferredPrompt;
        deferredPrompt = undefined;
        await prompt.prompt();
        await prompt.userChoice;
        hideInstallActions();
        return;
      }

      ios.hidden = !("standalone" in navigator);
      generic.hidden = !ios.hidden;
      instructions.showModal();
    });
  });
}

async function registerPwa() {
  if (!window.isSecureContext || !("serviceWorker" in navigator)) {
    return;
  }

  try {
    const registration = await navigator.serviceWorker.register("/service-worker.js", {
      scope: "/",
      updateViaCache: "none"
    });
    await registration.update();
  } catch (error) {
    console.warn("Kenny PWA registration was unavailable.", error);
  }
}

initializeInstallActions();
document.addEventListener("enhancedload", initializeInstallActions);
void registerPwa();

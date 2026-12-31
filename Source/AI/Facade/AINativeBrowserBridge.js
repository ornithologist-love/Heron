((origin, archivePicker) => {
  if (window !== window.top || window.location.origin !== origin) return;
  const transport = window.chrome.webview;
  const send = transport.postMessage.bind(transport);
  // If WebView2 has already handled Ctrl+W as a native accelerator it does
  // not dispatch the DOM event. This covers controllers that deliver it to the page.
  window.addEventListener("keydown", event => {
    if (window.location.hash !== "#heron-ai-view=dock" || !event.ctrlKey || event.metaKey ||
        event.altKey || event.shiftKey || event.key.toLowerCase() !== "w") return;
    event.preventDefault();
    event.stopImmediatePropagation();
    if (!event.repeat) send({ event: "heron-ai-dock-close" });
  }, true);
  globalThis.dshDesktop = {
    ...globalThis.dshDesktop,
    protocolVersion: 1,
    archivePicker,
    pickSidebarIcon(options) {
      const requestId = crypto.randomUUID();
      return new Promise((resolve, reject) => {
        const receive = ({ data }) => {
          if (data?.event !== "heron-ai-icon-picked" || data.requestId !== requestId) return;
          transport.removeEventListener("message", receive);
          if (data.failed) reject(new Error());
          else resolve(data.supported ? data.result ?? null : undefined);
        };
        transport.addEventListener("message", receive);
        try { send({ ...options, event: "heron-ai-pick-icon", requestId }); }
        catch (error) {
          transport.removeEventListener("message", receive);
          reject(error);
        }
      });
    },
    nativeBrowser: Object.freeze({
      send(command) {
        send({ ...command, event: "dsh-native-browser-command", version: 1 });
      },
      subscribe(listener) {
        const receive = ({ data }) => {
          if (data?.event === "dsh-native-browser-state" && data.version === 1) listener(data);
        };
        transport.addEventListener("message", receive);
        return () => transport.removeEventListener("message", receive);
      },
      subscribeCloseTab(listener) {
        const receive = ({ data }) => {
          if (data?.event === "heron-ai-close-tab" && data.version === 1 &&
              (data.guestId === null || (typeof data.guestId === "string" && data.guestId.length > 0 && data.guestId.length <= 256))) {
            listener(data.guestId);
          }
        };
        transport.addEventListener("message", receive);
        return () => transport.removeEventListener("message", receive);
      },
    }),
  };
})

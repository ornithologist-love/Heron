((origin, archivePicker) => {
  if (window !== window.top || window.location.origin !== origin) return;
  const transport = window.chrome.webview;
  const send = transport.postMessage.bind(transport);
  globalThis.dshDesktop = {
    ...globalThis.dshDesktop,
    protocolVersion: 1,
    archivePicker,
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

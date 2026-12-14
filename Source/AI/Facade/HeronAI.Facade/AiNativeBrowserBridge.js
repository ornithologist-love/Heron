(origin => {
  if (window !== window.top || window.location.origin !== origin) return;
  const transport = window.chrome.webview;
  const send = transport.postMessage.bind(transport);
  globalThis.dshDesktop = {
    ...globalThis.dshDesktop,
    protocolVersion: 1,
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
    }),
  };
})

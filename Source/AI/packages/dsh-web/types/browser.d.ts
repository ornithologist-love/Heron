export {}

// Cordis uses NodeJS.Signals, but the Web client's global timer is Window.setTimeout.
declare global {
  function setTimeout(...args: Parameters<Window['setTimeout']>): ReturnType<Window['setTimeout']>
}

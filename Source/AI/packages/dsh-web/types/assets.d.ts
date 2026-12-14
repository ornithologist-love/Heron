declare module '*.css?inline' {
  const css: string
  export default css
}

declare module '*.mjs?raw' {
  const script: string
  export default script
}

declare module '*.svg' {
  const url: string
  export default url
}

declare module '*.webp' {
  const url: string
  export default url
}

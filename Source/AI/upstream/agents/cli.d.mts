export function resolveCli(id: 'codex' | 'cursor' | 'agy'): Promise<string | undefined>
export function commandInvocation(file: string, args: string[]): {
  file: string
  args: string[]
  windowsVerbatimArguments?: boolean
}

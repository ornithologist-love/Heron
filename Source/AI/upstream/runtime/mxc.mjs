import { fileURLToPath } from 'node:url'
import path from 'node:path'
import { SandboxProvider, canonicalPath } from '@deepseek-ai/dsh-sandbox'

const runtime = fileURLToPath(new URL('../maf/Heron.AI.MAF.dll', import.meta.url))
// Never resolve the runner from the command's working directory on Windows.
const dotnet = process.platform === 'win32'
  ? path.join(process.env.DOTNET_ROOT || process.env.ProgramFiles, process.env.DOTNET_ROOT ? '' : 'dotnet', 'dotnet.exe')
  : 'dotnet'

export default class MXCSandbox extends SandboxProvider {
  async confine(argv, policy, signal) {
    signal?.throwIfAborted()
    return {
      argv: [dotnet, runtime, '--mxc-exec', policy.mode, canonicalPath(policy.workspaceRoot), '--', ...argv],
      enforcement: 'full',
      denialSignatures: ['access is denied', 'is denied', 'permission denied', 'read-only file system', 'operation not permitted', '拒绝访问'],
      runnerFailureRules: [{ allowedExitCodes: [125], fatalSignatures: ['[heron-mxc]'] }]
    }
  }
}

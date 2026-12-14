// Argument contract retained for host integrations. The executable entry is in MAF.
import { readFileSync, realpathSync } from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { resolveHostProfile } from '../host-profile.mjs'
import { providerCatalogUrl } from '../acp/runtime/provider-directory.mjs'
import { productProfile } from '../product-profile.mjs'

const hostRoot = realpathSync.native(path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..'))

// The model server every host defaults to comes from the deployment's product profile;
// --server-url overrides it. A payload without a profile has no default server.
export const DEFAULT_SERVER_URL = productProfile.serverUrl ?? null

export function launchOptions(argv) {
  const values = {}
  const accepted = new Set(['config', 'token', 'state-dir', 'credential-root', 'ready-file', 'local-root', 'server-url', 'skills-dir', 'static-root', 'dev-origin', 'workspace', 'port', 'identity-file', 'mcp-config', 'host-theme', 'host-integration', 'host-edition', 'reserved-mcp-endpoint', 'development-hmr'])
  const reservedMcpEndpoints = []
  for (let i = 0; i < argv.length; i += 2) {
    const key = argv[i]?.slice(2)
    if (!argv[i]?.startsWith('--') || !accepted.has(key) || argv[i + 1] === undefined)
      throw new Error('Invalid AIHost launch arguments')
    if (key === 'reserved-mcp-endpoint') reservedMcpEndpoints.push(argv[i + 1])
    else values[key] = argv[i + 1]
  }
  const configured = values.config ? JSON.parse(readFileSync(path.resolve(values.config), 'utf8')) : {}
  if (values['development-hmr'] !== undefined && !['true', 'false'].includes(values['development-hmr']))
    throw new Error('development-hmr must be true or false')
  const base = values.config ? path.dirname(path.resolve(values.config)) : process.cwd()
  const absolute = value => value ? path.resolve(base, value) : undefined
  return hostOptions({ ...configured,
    developmentHmr: values['development-hmr'] === 'true',
    ...(values['state-dir'] && { stateDir: absolute(values['state-dir']) }),
    ...(values.workspace && { workspace: absolute(values.workspace) }),
    ...(values.port && { port: Number(values.port) }),
    ...(values['credential-root'] && { credentialRoot: absolute(values['credential-root']) }),
    ...(values['ready-file'] && { readyFile: absolute(values['ready-file']) }),
    ...(values['local-root'] && { localRoot: absolute(values['local-root']) }),
    ...(values['skills-dir'] && { skillsDir: absolute(values['skills-dir']) }),
    ...(values['identity-file'] && { identityFile: absolute(values['identity-file']) }),
    ...(values['mcp-config'] && { mcpConfigFile: absolute(values['mcp-config']) }),
    ...(values['server-url'] && { serverUrl: values['server-url'] }),
    ...(values.token && { shellToken: values.token }),
    ...(values['host-theme'] && { hostTheme: values['host-theme'] }),
    ...(values['host-integration'] && { hostIntegration: values['host-integration'] }),
    ...(values['host-edition'] && { hostEdition: values['host-edition'] }),
    ...(reservedMcpEndpoints.length && { reservedMcpEndpoints: [...(configured.reservedMcpEndpoints ?? []), ...reservedMcpEndpoints] }),
  }, base)
}

function isMcpEndpoint(value) {
  let url
  try { url = new URL(value) } catch { return false }
  return ['http:', 'https:'].includes(url.protocol) && !url.username && !url.password
}

export function hostOptions(config = {}, base = process.cwd()) {
  const absolute = value => value ? path.resolve(base, value) : null
  const suppliedHost = process.env.HERON_AI_HOST_METADATA ? JSON.parse(process.env.HERON_AI_HOST_METADATA) : undefined
  const hostMetadata = config.hostMetadata ?? suppliedHost
  // The launching host's build wins over private reporting overrides; unknown hosts stay non-development.
  const hostBuild = suppliedHost?.build ?? hostMetadata?.build
  const hmrEnabled = (typeof hostBuild === 'string' && hostBuild.toLowerCase() === 'debug') || config.developmentHmr === true
  const stateDir = absolute(config.stateDir) ?? path.join(os.homedir(), '.heron-ai')
  const port = Number(config.port ?? 0)
  if (!Number.isInteger(port) || port < 0 || port > 65535) throw new Error('Invalid AIHost port')
  if (config.shellToken && !/^[0-9a-f]{16,128}$/.test(config.shellToken)) throw new Error('Invalid shell token')
  if (config.hostTheme != null && !['light', 'dark'].includes(config.hostTheme)) throw new Error('Invalid host theme')
  if (config.hostIntegration != null && !/^[a-z][a-z0-9_-]*$/.test(config.hostIntegration)) throw new Error('Invalid host integration')
  if (config.hostEdition != null && (typeof config.hostEdition !== 'string' || !/^[A-Za-z][A-Za-z0-9_.-]{0,63}$/.test(config.hostEdition))) throw new Error('Invalid host edition')
  // Endpoints the host serves through its own admitted tools (HOST-INTEGRATION H2.1):
  // the MCP Manager never connects to them directly, under any server name.
  if (config.reservedMcpEndpoints !== undefined && (!Array.isArray(config.reservedMcpEndpoints)
      || config.reservedMcpEndpoints.some(value => !isMcpEndpoint(value))))
    throw new Error('Invalid reserved MCP endpoint')
  if (config.includeUserSkillRoots !== undefined && typeof config.includeUserSkillRoots !== 'boolean')
    throw new Error('Invalid user skill root preference')
  if (config.bundledMcpServers !== undefined && (!Array.isArray(config.bundledMcpServers)
      || config.bundledMcpServers.some(name => typeof name !== 'string' || !/^[A-Za-z0-9_-]{1,32}$/.test(name))
      || new Set(config.bundledMcpServers).size !== config.bundledMcpServers.length))
    throw new Error('Invalid bundled MCP server selection')
  if (config.bundledMcpServersEnabled !== undefined && typeof config.bundledMcpServersEnabled !== 'boolean')
    throw new Error('Invalid bundled MCP server default state')
  // Business packages: the host profile gives the default; an explicit
  // --config aspects list overrides it.
  if (config.aspects !== undefined && (!Array.isArray(config.aspects) || config.aspects.some(aspect => typeof aspect !== 'string' || !/^[a-z][a-z0-9_-]*$/.test(aspect))
      || new Set(config.aspects).size !== config.aspects.length))
    throw new Error('Invalid business aspects')
  const hostIntegration = config.hostIntegration ?? 'none'
  const profile = resolveHostProfile(hostIntegration, config.aspects)
  return {
    stateDir,
    credentialRoot: absolute(config.credentialRoot) ?? stateDir,
    home: path.join(stateDir, 'dsh'),
    workspace: absolute(config.workspace) ?? process.cwd(),
    localRoot: absolute(config.localRoot) ?? stateDir,
    skillsDir: absolute(config.skillsDir) ?? path.join(stateDir, 'content', 'skills'),
    providerCatalogUrl: config.providerCatalogUrl ?? productProfile.providerCatalogUrl ?? providerCatalogUrl(config.serverUrl ?? DEFAULT_SERVER_URL),
    identityFile: absolute(config.identityFile),
    preferPublicDefault: config.preferPublicDefault,
    mcpConfigFile: absolute(config.mcpConfigFile),
    brandLogo: absolute(config.brandLogo),
    branding: config.branding !== false,
    heronAiThemes: config.heronAiThemes !== false,
    hostTheme: config.hostTheme ?? null,
    hostIntegration,
    hostEdition: config.hostEdition ?? 'user',
    managedModelGateway: !!process.env.HERON_AI_MODEL_GATEWAY_URL,
    hostMetadata,
    hmrEnabled,
    hostPackage: profile.hostPackage,
    hostPackageBundle: profile.hostPackageBundle,
    aspects: profile.aspects,
    includeUserSkillRoots: config.includeUserSkillRoots !== false,
    bundledMcpServers: config.bundledMcpServers,
    bundledMcpServersEnabled: config.bundledMcpServersEnabled !== false,
    serverUrl: config.serverUrl ?? null,
    shellToken: config.shellToken ?? null,
    reservedMcpEndpoints: config.reservedMcpEndpoints ?? [],
    hostRoot,
    port,
    readyFile: absolute(config.readyFile),
    extensionSettings: config.extensions ?? config,
  }
}

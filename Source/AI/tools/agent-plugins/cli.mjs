import { writeFile } from 'node:fs/promises'
import path from 'node:path'
import { parseArgs } from 'node:util'
import { AGENT_PLUGIN_EXPORT_FORMATS, exportAgentPlugin } from './export.mjs'
import { discoverAgentPluginCandidates } from './import-adapters.mjs'
import { prepareAgentPlugin } from './import-manager.mjs'

const usage = [
  'node tools/agent-plugins/cli.mjs discover --source <codex|claude-code|antigravity>',
  'node tools/agent-plugins/cli.mjs preview <input>',
  'node tools/agent-plugins/cli.mjs import <input> --output <new-directory> [--server <id>] [--skill <name>] [--allow-stdio]',
  'node tools/agent-plugins/cli.mjs export --directory <plugin-folder> --output <new-file.zip> [--format <target>]',
  'Input: --directory <folder-or-zip> or --source <client> --candidate <id>.',
  'Repeat --server or --skill to select components. Omit both to select all.',
  'Formats: ' + AGENT_PLUGIN_EXPORT_FORMATS.join(', ') + ' (default: standard).',
].join('\n')

async function run([action, ...args]) {
  if (!action || action === '--help') return console.log(usage)
  const string = { type: 'string' }
  const list = { type: 'string', multiple: true, default: [] }
  const input = { directory: string, source: string, candidate: string }
  const options = {
    discover: { source: string },
    preview: input,
    import: { ...input, output: string, server: list, skill: list, 'allow-stdio': { type: 'boolean' } },
    export: { directory: string, output: string, format: string },
  }
  if (!Object.hasOwn(options, action)) throw Error(usage)
  const { values } = parseArgs({ args, options: options[action] })
  const { directory, source, candidate, format } = values
  const output = values.output && path.resolve(values.output)
  if (action === 'discover') {
    console.log(JSON.stringify(await discoverAgentPluginCandidates(source), null, 2))
    return
  }
  if (action === 'export') {
    if (!directory || !output || path.extname(output).toLowerCase() !== '.zip') throw Error(usage)
    const { bytes } = await exportAgentPlugin(path.resolve(directory), { format, bundled: true })
    await writeFile(output, bytes, { flag: 'wx', mode: 0o600 })
  } else {
    if (directory ? source || candidate : !source || !candidate) throw Error(usage)
    if (action === 'import' && !output) throw Error(usage)
    const snapshot = await prepareAgentPlugin(directory ? { directory: path.resolve(directory) } : { source, candidate }, { output })
    try {
      const { preview } = snapshot
      console.log(JSON.stringify(preview, null, 2))
      if (action === 'preview') return
      const all = !values.server.length && !values.skill.length
      await snapshot.commit({
        serverIds: all ? preview.servers.map(row => row.id) : values.server,
        skillNames: all ? preview.skills.map(row => row.name) : values.skill,
        allowStdio: values['allow-stdio'],
      })
    } finally { await snapshot.discard() }
  }
  console.log(output)
}

run(process.argv.slice(2)).catch(error => {
  console.error(error.message)
  process.exitCode = 1
})

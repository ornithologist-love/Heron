const ts = require(require.resolve('typescript', {paths: [process.argv[2]]}))
const file = ts.createSourceFile('audit.ts', require('fs').readFileSync(0, 'utf8'), ts.ScriptTarget.Latest)
process.exitCode = file.parseDiagnostics.length ? 1 : 0

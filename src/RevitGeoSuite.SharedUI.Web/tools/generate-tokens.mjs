// Writes the add-in's colour tokens from the vendored Kanizu tokens.css (see tokens-adapter.mjs).
//
//   node tools/generate-tokens.mjs          write both files
//   node tools/generate-tokens.mjs --check  fail if either file is out of date
//
// To take a new Kanizu palette, copy kanizu docs/design/tokens.css over src/styles/kanizu-tokens.css
// unchanged, update its SHA-256 in src/lib/__tests__/tokens.test.ts, and run this.
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { adaptTokens } from './tokens-adapter.mjs'

const web = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const source = path.join(web, 'src/styles/kanizu-tokens.css')
const targets = {
  css: path.join(web, 'src/styles/tokens.generated.css'),
  csharp: path.join(web, '../RevitGeoSuite.SharedUI/Theme/KanizuTokens.g.cs')
}

const generated = adaptTokens(fs.readFileSync(source, 'utf8'))
const check = process.argv.includes('--check')
let stale = false
for (const [kind, target] of Object.entries(targets)) {
  const text = generated[/** @type {'css' | 'csharp'} */ (kind)]
  const current = fs.existsSync(target) ? fs.readFileSync(target, 'utf8').replace(/\r\n/g, '\n') : null
  if (current === text) continue
  if (check) {
    console.error(`${path.relative(web, target)} is out of date. Run npm run tokens.`)
    stale = true
  } else {
    fs.mkdirSync(path.dirname(target), { recursive: true })
    fs.writeFileSync(target, text)
    console.log(`wrote ${path.relative(web, target)}`)
  }
}
process.exit(stale ? 1 : 0)

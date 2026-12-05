// Packs the single-file build into the embedded resource consumed by
// S3Sharp.Hosting. Fails the build when the gzip budget is exceeded: the
// 250 KiB ceiling is a hard acceptance criterion for M6.
import { readFileSync, writeFileSync, mkdirSync, statSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { gzipSync } from 'node:zlib'

const here = dirname(fileURLToPath(import.meta.url))
const htmlPath = resolve(here, '../dist/index.html')
const outPath = resolve(here, '../../src/S3Sharp.Hosting/Admin/admin.html.gz')
const budget = 250 * 1024

const html = readFileSync(htmlPath)
const gz = gzipSync(html, { level: 9 })

mkdirSync(dirname(outPath), { recursive: true })
writeFileSync(outPath, gz)

const kib = (n) => (n / 1024).toFixed(1)
console.log(`single-file html : ${kib(html.length)} KiB`)
console.log(`embedded gzip    : ${kib(gz.length)} KiB -> ${outPath}`)

if (gz.length >= budget) {
  console.error(`error: admin.html.gz is ${kib(gz.length)} KiB, budget is 250.0 KiB`)
  process.exit(1)
}

import fs from "node:fs"
import path from "node:path"
import { fileURLToPath } from "node:url"
import zlib from "node:zlib"

const root = path.resolve(fileURLToPath(new URL("..", import.meta.url)))
const publicRoot = path.join(root, "public")
const versionDir = path.join(publicRoot, "local-office")
const x2tDir = path.join(publicRoot, "x2t")

function packageDir(name) {
  return path.join(root, "node_modules", ...name.split("/"))
}

function overlay(source, destination) {
  if (!fs.existsSync(source)) throw new Error(`Missing source: ${source}`)
  fs.cpSync(source, destination, {
    recursive: true,
    force: true,
    dereference: true,
  })
}

for (const target of [versionDir, x2tDir]) {
  if (fs.existsSync(target)) fs.rmSync(target, { recursive: true, force: true })
  fs.mkdirSync(target, { recursive: true })
}

const officePackage = packageDir("onlyoffice-web-local")
const officeDist = path.join(officePackage, "dist")

if (!fs.existsSync(officeDist)) {
  throw new Error("Missing onlyoffice-web-local assets. Run pnpm install first.")
}

// Keep the application shell and SDK from the same package. Mixing majors is
// known to fail during the editor bootstrap (XRegExp / Asc constructors).
for (const directory of ["web-apps", "sdkjs", "fonts", "img"]) {
  overlay(path.join(officeDist, directory), path.join(versionDir, directory))
}

// The npm distribution omits four CJK font blobs used by the 7.4 renderer.
// Copy supplemental fonts when available from the local licensed font cache.
const supplementalFonts = path.join(root, "assets", "onlyoffice-fonts")
for (const name of [
  "229", "230", "231", "234", "235", "236", "237", "238",
  "287", "288", "323", "324", "327", "328", "329", "330",
  "331", "332", "333", "334",
]) {
  const fontSource = path.join(supplementalFonts, name)
  if (fs.existsSync(fontSource)) {
    fs.copyFileSync(fontSource, path.join(versionDir, "fonts", name))
  }
}

// Several Microsoft font blobs are not redistributed by the npm package and
// are not open-source assets. Keep the named fonts available in the document
// model, but resolve them to bundled compatible faces instead of issuing
// guaranteed 404 requests for absent proprietary blobs.
const allFontsPath = path.join(versionDir, "sdkjs", "common", "AllFonts.js")
let allFontsSource = fs.readFileSync(allFontsPath, "utf8")
for (const [missingDefinition, fallbackDefinition] of [
  [
    '["Garamond",89,0,91,0,90,0,-1,-1]',
    '["Garamond",327,0,330,0,328,0,329,0]',
  ],
  [
    '["Palatino Linotype",294,0,297,0,295,0,296,0]',
    '["Palatino Linotype",327,0,330,0,328,0,329,0]',
  ],
  [
    '["Consolas",250,0,252,0,251,0,253,0]',
    '["Consolas",264,0,267,0,265,0,266,0]',
  ],
  [
    '["Segoe UI",305,0,-1,-1,306,0,-1,-1]',
    '["Segoe UI",223,0,226,0,224,0,225,0]',
  ],
  [
    '["Wide Latin",125,0,-1,-1,-1,-1,-1,-1]',
    '["Wide Latin",223,0,-1,-1,-1,-1,-1,-1]',
  ],
  [
    '["FangSong",316,0,-1,-1,-1,-1,-1,-1]',
    '["FangSong",319,0,-1,-1,-1,-1,-1,-1]',
  ],
  [
    '["KaiTi",318,0,-1,-1,-1,-1,-1,-1]',
    '["KaiTi",319,0,-1,-1,-1,-1,-1,-1]',
  ],
  [
    '["SimHei",317,0,-1,-1,-1,-1,-1,-1]',
    '["SimHei",287,0,-1,-1,288,0,-1,-1]',
  ],
  [
    '["STZhongsong",204,0,-1,-1,-1,-1,-1,-1]',
    '["STZhongsong",319,0,-1,-1,-1,-1,-1,-1]',
  ],
]) {
  if (!allFontsSource.includes(missingDefinition)) {
    throw new Error(`Unexpected AllFonts definition: ${missingDefinition}`)
  }
  const fallbackFonts = [...fallbackDefinition.matchAll(/(?:\[|,)(\d+),0/g)]
  const hasFallbackFonts = fallbackFonts.every(([, name]) =>
    fs.existsSync(path.join(versionDir, "fonts", name)),
  )
  const replacement = hasFallbackFonts
    ? fallbackDefinition
    : fallbackDefinition.replace(/,.*\]$/, ",223,0,226,0,224,0,225,0]")
  allFontsSource = allFontsSource.replace(missingDefinition, replacement)
}
fs.writeFileSync(allFontsPath, allFontsSource)
fs.writeFileSync(
  `${allFontsPath}.gz`,
  zlib.gzipSync(Buffer.from(allFontsSource), { level: 6 }),
)

// OnlyOffice 7.4's desktop page can initialize its header before a view-only
// session has a username. Guard the bundled header component instead of
// allowing an undefined avatar label to abort the presentation bootstrap.
for (const appName of ["documenteditor", "spreadsheeteditor", "presentationeditor"]) {
  const appScript = path.join(
    versionDir,
    "web-apps",
    "apps",
    appName,
    "main",
    "app.js",
  )
  let source = fs.readFileSync(appScript, "utf8")
  const marker = "setUserName:function(t){return this.options.userName=t,"
  if (!source.includes(marker)) {
    throw new Error(`Unexpected setUserName implementation in ${appName}`)
  }
  source = source.replace(
    marker,
    "setUserName:function(t){if(!t)return this;this.options.userName=t,",
  )
  fs.writeFileSync(appScript, source)
  fs.writeFileSync(`${appScript}.gz`, zlib.gzipSync(Buffer.from(source), { level: 6 }))
}

// X2T is served from its own URL because DMS runs it in a dedicated worker.
// Copy the .gz companions too so the Rust gateway can send precompressed WASM.
for (const name of ["x2t.js", "x2t.js.gz", "x2t.wasm", "x2t.wasm.gz"]) {
  fs.copyFileSync(path.join(officeDist, "wasm", "x2t", name), path.join(x2tDir, name))
}

// The package build sets locateFile to `prefix + path`. Inside a blob worker,
// prefix is empty, so the browser tries to resolve the invalid URL `x2t.wasm`.
// Anchor it to the public x2t URL and regenerate the matching gzip companion.
const x2tScript = path.join(x2tDir, "x2t.js")
let x2tSource = fs.readFileSync(x2tScript, "utf8")
const locateFilePattern =
  /Module\.locateFile = function\(path, prefix\) \{\s*return prefix \+ path \+ suffix;\s*\};/
if (!locateFilePattern.test(x2tSource)) {
  throw new Error("Unexpected x2t.js locateFile implementation")
}
x2tSource = x2tSource.replace(
  locateFilePattern,
  'Module.locateFile = function(path) { return new URL(path, self.location.origin + "/office/x2t/").href; };',
)
fs.writeFileSync(x2tScript, x2tSource)
fs.writeFileSync(
  `${x2tScript}.gz`,
  zlib.gzipSync(Buffer.from(x2tSource), { level: 9 }),
)

// DMS keeps one hidden iframe for browser/runtime warm-up. The npm package
// does not ship this application-level file, so provide the intentionally
// empty document expected by that iframe.
const preloadDir = path.join(versionDir, "web-apps", "apps", "api", "documents")
fs.mkdirSync(preloadDir, { recursive: true })
fs.writeFileSync(
  path.join(preloadDir, "preload.html"),
  "<!doctype html><html><head><meta charset=\"utf-8\"></head><body></body></html>\n",
)

const formulaLanguageSource = path.join(
  root,
  "assets",
  "onlyoffice-resources",
  "formula-lang",
)
const formulaLanguageTarget = path.join(publicRoot, "resources", "formula-lang")
fs.mkdirSync(formulaLanguageTarget, { recursive: true })
for (const name of ["zh.json", "zh_desc.json"]) {
  fs.copyFileSync(
    path.join(formulaLanguageSource, name),
    path.join(formulaLanguageTarget, name),
  )
}

// Rust serves the .gz companion transparently. Precompress large SDK/font
// files at build time so the first editor load never pays CPU compression cost.
let compressedFiles = 0
let compressedBytes = 0
for (const entry of fs.readdirSync(versionDir, { recursive: true })) {
  const source = path.join(versionDir, entry)
  if (!fs.statSync(source).isFile() || source.endsWith(".gz")) continue
  const stats = fs.statSync(source)
  const gzip = `${source}.gz`
  if (stats.size < 64 * 1024 || fs.existsSync(gzip)) continue
  const compressed = zlib.gzipSync(fs.readFileSync(source), { level: 6 })
  fs.writeFileSync(gzip, compressed)
  compressedFiles++
  compressedBytes += compressed.length
}

const stat = (dir) => {
  let bytes = 0
  let files = 0
  for (const entry of fs.readdirSync(dir, { recursive: true })) {
    const file = path.join(dir, entry)
    if (fs.statSync(file).isFile()) {
      bytes += fs.statSync(file).size
      files++
    }
  }
  return { files, mb: +(bytes / 1048576).toFixed(1) }
}

for (const entry of ["main/app.js", "main/index.html"]) {
  if (!fs.existsSync(path.join(versionDir, "web-apps", "apps", "documenteditor", entry))) {
    throw new Error(`The assembled OnlyOffice package is missing documenteditor/${entry}`)
  }
}
if (!fs.existsSync(path.join(x2tDir, "x2t.wasm"))) {
  throw new Error("The assembled x2t runtime is missing x2t.wasm")
}

console.log("DMS Office assets: " + JSON.stringify({
  version: stat(versionDir),
  x2t: stat(x2tDir),
  precompressed: {
    files: compressedFiles,
    mb: +(compressedBytes / 1048576).toFixed(1),
  },
}))

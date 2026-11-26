import fs from "node:fs"
import path from "node:path"
import crypto from "node:crypto"

const registry = process.argv[2] || "https://docker.1ms.run"
const image = process.argv[3] || "heizicao/office-website"
const reference = process.argv[4] || "latest"
const outDir = path.resolve(process.argv[5] || "image")

fs.mkdirSync(outDir, { recursive: true })

async function getToken() {
  const params = new URLSearchParams({
    service: new URL(registry).host,
    scope: `repository:${image}:pull`,
  })
  const response = await fetch(`${registry}/openapi/v1/auth/token?${params}`)
  if (!response.ok) throw new Error(`token failed: ${response.status}`)
  const body = await response.json()
  return body.token || body.access_token
}

async function fetchVerified(url, expectedSize, digest, filePath, token) {
  const response = await fetch(url, {
    headers: token ? { authorization: `Bearer ${token}` } : {},
  })
  if (!response.ok) throw new Error(`download failed ${response.status}: ${url}`)
  const buffer = Buffer.from(await response.arrayBuffer())
  if (buffer.length !== expectedSize) {
    throw new Error(`size mismatch: expected ${expectedSize}, got ${buffer.length}`)
  }
  if (digest) {
    const actual = `sha256:${crypto.createHash("sha256").update(buffer).digest("hex")}`
    if (actual !== digest) throw new Error(`digest mismatch: expected ${digest}, got ${actual}`)
  }
  fs.writeFileSync(filePath, buffer)
  console.log(`saved ${path.basename(filePath)} (${(buffer.length / 1048576).toFixed(1)} MiB)`)
}

const token = await getToken()
const headers = {
  authorization: `Bearer ${token}`,
  accept: [
    "application/vnd.docker.distribution.manifest.v2+json",
    "application/vnd.oci.image.manifest.v1+json",
    "application/vnd.docker.distribution.manifest.list.v2+json",
  ].join(", "),
}
const manifestResponse = await fetch(
  `${registry}/v2/${image}/manifests/${reference}`,
  { headers },
)
if (!manifestResponse.ok) {
  throw new Error(`manifest failed: ${manifestResponse.status}`)
}
const manifest = await manifestResponse.json()
fs.writeFileSync(path.join(outDir, "manifest.json"), JSON.stringify(manifest, null, 2))

await fetchVerified(
  `${registry}/v2/${image}/blobs/${manifest.config.digest}`,
  manifest.config.size,
  manifest.config.digest,
  path.join(outDir, "config.json"),
  token,
)

const layers = []
for (let index = 0; index < manifest.layers.length; index++) {
  const layer = manifest.layers[index]
  const file = path.join(
    outDir,
    `layer-${String(index + 1).padStart(2, "0")}.tar.gz`,
  )
  await fetchVerified(
    `${registry}/v2/${image}/blobs/${layer.digest}`,
    layer.size,
    layer.digest,
    file,
    token,
  )
  layers.push({ index: index + 1, file, digest: layer.digest, size: layer.size })
}

fs.writeFileSync(
  path.join(outDir, "layers.json"),
  JSON.stringify({ registry, image, reference, layers }, null, 2),
)

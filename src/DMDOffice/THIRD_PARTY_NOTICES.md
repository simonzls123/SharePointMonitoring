# Third-party notices

## DMS Office

- Source: <https://gitcode.com/gh_mirrors/of/office-website>
- Imported mirror revision: `d970460`
- License: GNU Affero General Public License v3.0
- Upstream copyright and the complete license text are preserved in
  `LICENSE.txt` and the source files.

This repository adapts the upstream editor page for same-origin document
loading and writeback. Those modified files remain under AGPL-3.0.

## onlyoffice-web-local

- Package: `onlyoffice-web-local@1.0.2`
- License: MIT

The package bundles OnlyOffice/EuroOffice web applications, SDK JavaScript,
fonts and the x2t WebAssembly runtime. Files copied from that package retain
their embedded copyright and license notices. Redistribution must comply with
those notices in addition to the package's MIT license.

Four CJK font blobs omitted by the npm distribution (`327`-`330`) were cached
from the renderer's documented fallback endpoint
`https://bangong.360.cn/office/fonts/` so runtime startup remains offline and
does not contact that host:

- `327`: `d6551913cb37420f08e87f316f080db7458b637a841de998a180e13273283955`
- `328`: `d053a0f17a5fdbe045547217566895d6e155d969232010830f41f4def5a66848`
- `329`: `ce4fd9483872c15b6ef803a3ed7f38d7ccf783e463415f056b2a61d2fe5cc37c`
- `330`: `c89919c929a83210af0e2de7504e7f02ae3ce37fbe6ec01c3f2aff37bb4d5354`
- `229`: `03f803639cd4a9a1f966ae74e8f410802f827262b51a80e2adc0fb2d5efff2d5`
- `230`: `31976a16639e70c71deb0639c645980cc97c7418c986eeb04a9fb4d7ed49a4ad`
- `231`: `045ba5f7c5cb35439988fce75283efc97f09599b2170a2947009e05802fd56b8`
- `234`: `99b3a65a298aa019019411e67be18f4e01089ce658bfc9c875ecfdbcf725994b`
- `287`: `4e2f80ef7acfcbb7e5cb8b5b993feaefa5ef43c3ebcba6c3f14a98993cf4d68e`
- `288`: `b66c0fc6bfa94ab06c3ddb8d6d79c7d8a887b77d430f073896313d9e566d04e5`
- `235`: `7d94236c681c6aa3d5f2d2831a9ef13dffc52a4572bec228b192e9a1f3fd242f`
- `236`: `7db8026e743b06658f0d9e3c73cfdf9af6bcec43b39f7962b351abb44ac62636`
- `237`: `1424bb1c4c88debb6033c0bc9716f61cc7f79177fcdfd4ae83a7b930103269bc`
- `238`: `8430cd7ab619961e377c6c797a4a60e0bdf4f94dd07a1f94503d78c80435135a`
- `323`: `e02f5049d3729281cfc780ebba39a26ea8603c9c0db1e91d7e09ecb25ce8763d`
- `324`: `ecd9d37c44a0788cbbdd86b59dd6762757098d0988bcce3ddcd65375dca2b981`
- `331`: `6b791cd2df793799b25b99ef194c2ad6968cf7c71f3a33c2b2cd389df2db436e`
- `332`: `1945b75897d731e54387b4578f3a4826b940dbbf71b739be7d50f522071b3c69`
- `333`: `e40b5b95d37d327af188bba591a70fb83a61ea791c7234672aa5eeddf81da3f8`
- `334`: `b6044ef1aefaed3e0b9152a35a53b9fefce468fce42e448f3d89d33d35c91293`

These font files remain subject to their upstream font licenses. Verify
redistribution rights for the target deployment before publishing the package.

The Chinese spreadsheet formula descriptions (`formula-lang/zh.json` and
`formula-lang/zh_desc.json`) are retained from the same OnlyOffice-compatible
runtime asset set:

- `zh.json`: `93d461975642d2b5395f531478e8075ca6901bef44c113de49a62ab284e7f418`
- `zh_desc.json`: `58f96d0834c3714d7e6fbdcb8709712f77675a1f2303c738e88588b490d9ac75`


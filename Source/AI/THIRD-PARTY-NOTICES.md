# Third-party notices

The root [MIT license](LICENSE) covers Heron.AI's first-party source. It does not replace the copyright notices or licenses of third-party components, including dependencies, submodules, fonts, native binaries and artwork.

The source distribution retains these upstream licenses:

| Component | License | Original notice |
| --- | --- | --- |
| DeepSeek Harness and its separately licensed components | MIT and component-specific notices | [DSH Web license](packages/dsh-web/LICENSE) and [source revisions](config/upstreams.json) |
| DSH MCP Manager | MIT | [License](packages/dsh-web/clients/mcp-manager/LICENSE) |
| DSH Skill Manager | MIT | [License](packages/dsh-web/clients/skill-manager/LICENSE) |
| DSH Better Sidebar | MIT | [License](packages/dsh-web/clients/docking/LICENSE) |
| Markdown editor source from DSH Better Sidebar | MIT | [License](packages/dsh-web/clients/markdown-editor/LICENSE) |
| Native Browser front-end source from DSH | MIT | [License](packages/dsh-web/clients/browser/LICENSE) |
| DSH ACP Adapter | MIT | [License](Runtime/ACP/LICENSE) · [Upstream source](https://github.com/zaimokuza-yoshiteru/dsh-acp-adapter) |
| Google Sans | SIL OFL 1.1 | [Original notice](packages/dsh-web/assets/typography/google-sans/OFL.txt) |
| Noto Sans SC | SIL OFL 1.1 | [Original notice](packages/dsh-web/assets/typography/noto-sans-sc/OFL.txt) |
| IBM Plex Mono | SIL OFL 1.1 | [Original notice](packages/dsh-web/assets/typography/ibm-plex-mono/OFL.txt) |
| Model and quota icons from LobeHub | MIT | [Model icons notice](packages/dsh-web/assets/model-logos/LICENSE.lobe-icons), [quota icons notice](packages/dsh-web/clients/quota/assets/LICENSE.lobe-icons) |

Installed npm and NuGet dependencies retain their own licenses. The runtime keeps the notices shipped in retained dependency packages; the source lockfile and upstream source metadata identify the selected versions. Product names and logos remain the property of their respective owners.

The runtime copies its first-party license and this notice to Runtime. Source links in that runtime copy refer to the corresponding source distribution; dependency-specific notices remain alongside the installed dependencies.

# MyPanel

[简体中文](README.md) | [English](README_EN.md)

**MyPanel — the new-generation Windows AI panel with first-class AI Agent integration.**

MyPanel is a local development environment panel for Windows 10 / 11, and an **AI-native Windows panel built for the AI Agent era**. It brings the runtimes, services and sites your websites need together in one window, and registers itself automatically as a local execution service for AI coding agents: once installed, there is nothing to configure by hand and no pile of commands to remember — just open the panel, or simply let your agent drive it, and get to work.

- **AI Agent native**: the installer registers MyPanel with zero configuration for WorkBuddy, Cursor, GitHub Copilot, Claude Code, opencode, Codex and other AI coding tools. Through MCP (18 tools), the `mypanel` command or `AGENTS.md`, agents can inspect status, create sites, start and stop services, and install or switch runtimes directly (see "Using MyPanel with AI agents" below).
- **Built-in tunneling for public access**: no public IP, no server to rent, no account to register, no domain and no router changes — click Public on a site row and your local site is published at a public HTTPS address with a scannable QR code, exposing only that site; when Cloudflare rate-limits quick tunnels or you need a permanent address, you can also use your own domain with a named tunnel (see "External access (tunneling)" below).
- **All-in-one development environment**: PHP, Python, Node.js, Go, Java, Rust, .NET, Ruby and other runtimes; Nginx / Apache / Caddy / Tomcat and other web servers; MySQL / MariaDB / PostgreSQL / SQL Server / Oracle / Redis / MongoDB and other databases; plus site management, PHP extensions, configuration and logs, and updates — all in one panel.
- **Light, portable, clean**: language and tool runtimes are installed portably with no registry writes; only SQL Server and Oracle run as Windows services, the official way.
- **Chinese / English**: the interface is available in **Chinese and English**. Chinese systems show Chinese automatically and other systems show English, and you can switch manually in Settings → Display language.

> In short: leave your local Windows web environment to MyPanel, and leave the thinking and coding to your AI Agent.

## Interface preview

The Overview page brings your sites, services and runtimes together on one screen, so you can see at a glance what is installed and what is running:

![Overview](screenshots/overview-en.png)

In Runtimes you can download new versions on demand, switch the default version, and see installed versions with their install paths:

![Runtimes](screenshots/runtimes-en.png)

## Key features

- **One-click start/stop**: opening MyPanel automatically starts all sites and services (this can be turned off in Settings), and the button in the page header can start or stop everything at any time. Each service can also be toggled individually.
- **Site management**: create sites with a domain, port, root folder and PHP version, with running status always visible. Each site can have its own Nginx rewrite rules (common presets plus custom rules), and can be started or stopped independently without affecting the others.
- **Public access (tunneling)**: every site row has a Public button that turns on Cloudflare Tunnel with one click — no account, no domain, no router changes. You get a public HTTPS address you can copy or open by scanning a QR code; you can also use your own domain (named tunnel): paste a Cloudflare Tunnel Token and your domain to get a fixed public address that is not affected by quick-tunnel rate limits; the tunnel disconnects when the site, everything, or the panel stops, resumes automatically when the site starts again, and reconnects on its own after network drops, exposing only that site — never your databases or other local services.
- **Runtimes**: install and switch between multiple versions of PHP, Python, Node.js, Go, Java, Rust, .NET, Ruby and other languages, as well as Nginx / Apache / Caddy / Tomcat and other web servers. Several versions can download at the same time, and you choose the default version.
- **Tools**: a dedicated Tools page in the sidebar groups basic tools (Git, Cloudflare Tunnel, DBX), package managers (Composer, Maven, Gradle), editors (VS Code, OpenIDEA) and agent tools (OpenCode, WorkBuddy, TRAE, Qoder, ZCode, MiniMax Code, Claude Code, Codex, Cursor). Editors and agent tools get a desktop shortcut on install, which is removed on uninstall; they can be updated from MyPanel or from inside the app itself, and MyPanel detects and syncs the new version automatically.
- **App updates**: open an app under Overview → Installed apps and use the Check for updates button at the top right of the details header — one button checks, downloads and installs (progress is shown right on the button). Only that version is updated, and only patch upgrades within the same version line are offered, never a major version jump (tools are not restricted to a version line and can update to the latest official version). After updating, the old version is removed and only the new one remains (sites bound to the old version switch automatically and restart, so sites stay online, and installed extensions and packages are synced automatically).
- **Multi-version sites**: different sites can be bound to different PHP / Python / Node.js / Go / Java versions and run independently without sharing the default version. When several sites use the same domain, dedicated access ports are assigned automatically, and Open takes you straight to the right site.
- **Databases and tools**: MySQL, MariaDB, PostgreSQL, SQL Server Express, Oracle AI Database Free, Redis and MongoDB can be installed, started and configured with one click, and every database lets you set a username and password in the app details that is synced automatically; Visual Studio Code, OpenIDEA, DBX, Composer, Maven, Gradle, Git, and tools such as OpenCode / WorkBuddy / TRAE / Qoder / ZCode / MiniMax Code / Claude Code / Codex / Cursor work out of the box.
- **PHP extensions**: view extension status online and install the ones you need; opening this from a PHP version's app details selects that version automatically, so nothing is installed into the wrong folder.
- **Configuration and logs**: open configuration files in Notepad to edit them, and read runtime logs in one place.
- **Background operation**: closing the window quietly moves MyPanel to the system tray; sites and services keep running, and double-clicking the tray icon brings the window back.
- **Automatic updates**: MyPanel checks for updates and downloads new versions in the background on startup; when an update is available, a green prompt appears after Help in the top menu bar and one click installs it. Opening the prompt while the download is still running only shows the same progress and never interrupts the download. You can also use Help → Check for updates, and the panel reopens automatically when installation finishes.
- **AI agent integration**: MyPanel registers itself as an execution service for WorkBuddy, Cursor, GitHub Copilot, Claude Code, opencode, Codex and other AI coding tools, so they can manage your local sites and runtimes directly (see the section below).

## External access (tunneling)

A signature feature of MyPanel: **no public IP, no server to rent, no account, no domain, no router changes** — one click publishes your local site at a public HTTPS address.

1. In Sites, click the **Public** button on the row of a site.
2. Click **Enable external access**. The first time, MyPanel downloads the official Cloudflare tunnel client automatically (about 55 MB, with a progress bar and percentage); every site then shares it.
3. A few seconds later the window shows the public address `https://xxx.trycloudflare.com`: click **Copy URL** to share it, or let people scan the **QR code** shown in the window; the Public button in the site list turns green.
4. Click **Disable external access** when you are done and the address stops working immediately.
5. When you need a fixed address or see "Cloudflare is temporarily limiting quick tunnel requests (429)", click **Use your own domain (fixed address, not rate-limited)** at the bottom of the window: paste a Cloudflare **Tunnel Token** and your public domain (point the tunnel's Public Hostname Service to the local address copied from the form), then click **Save and enable** to get `https://your-domain`, which stays the same after restarts.

- The default public address is temporary: it changes every time you enable access or restart the panel. It is meant for demos, quick sharing and mobile testing; once you configure your own domain, the address is fixed.
- Using your own domain requires a domain added to Cloudflare (a free account is enough); the Tunnel Token is encrypted at rest with Windows DPAPI, and multiple sites can share one tunnel.
- Only the selected site is exposed — never your databases or other local services — and multiple sites sharing one domain never get mixed up.
- Stopping the site, stopping everything or exiting the panel closes the tunnel; starting the site again (or Start all) brings it back automatically, and dropped connections reconnect on their own.

## Using MyPanel with AI agents

MyPanel works as a **local web environment execution service for every AI coding agent**: the agent writes code and thinks, while the messy work — installing environments, starting and stopping sites, switching versions — is handled by MyPanel, so the agent never has to hand-edit Nginx, hosts or PATH.

The installer writes three shared configurations automatically, so **neither users nor agents need to set anything up**:

- **`~/.mcp.json`**: a user-level global MCP configuration that registers the `mypanel` server. Every MCP-capable agent reads it at startup and automatically discovers 18 tools — view status, create/start/stop/delete sites, start/stop services, install/remove/switch default/update runtimes, install extensions, check for updates, and more.
- **`~/AGENTS.md`**: a cross-tool open-standard instruction file. Codex, opencode, Cursor, Windsurf, Cline, TRAE and others read it automatically and learn that this machine uses MyPanel for environments, so they should call the mypanel tools first.
- **`mypanel` command**: added to the user PATH automatically. Even if an agent does not support MCP and can only run shell commands, it can use `mypanel status`, `mypanel sites`, `mypanel site-start <site>`, `mypanel runtime-install php 8.4.27` and more (with `--json` output for programmatic parsing).

If the panel is not running when an agent calls in, it is started in tray mode automatically; there is always only one engine, so two panels never fight over ports or write configuration twice. Deleting sites or runtimes and stopping everything require a second confirmation, so nothing is removed by accident. Uninstalling MyPanel removes these three configurations without touching your other agent settings.

> To verify the integration: after upgrading, start a new agent session and ask "which PHP versions are installed on this machine". If it can list them, the connection is working.

## System requirements

- 64-bit Windows 10 or Windows 11
- The installer no longer bundles the .NET runtime, cutting the download from 133 MB to about 63 MB. On first install, the installer **automatically detects, downloads and installs the .NET 10 Desktop Runtime** (about 57 MB) — no need to hunt for it on Microsoft's website
- Install the runtimes you need inside the panel on first use; upgrading keeps your existing sites, configuration and database data

## Download and installation

Download `MyPanelSetup.exe`, double-click it and follow the wizard. When installation finishes, MyPanel shortcuts appear on the desktop and in the Start menu.

The installer needs administrator rights to write to Program Files, the Start menu and system settings, so Windows will ask for confirmation once — click Yes. If Windows shows a warning such as "Windows protected your PC", click More info → Run anyway; this is a common prompt for software without a digital signature and does not affect installation.

> During installation the .NET 10 Desktop Runtime is checked first: if it is missing, it is downloaded and installed silently (about 57 MB), with progress shown right in the installer window — no action needed. If a restricted network blocks the download, the window shows the official download link; install it and run the setup again.

The installer is not stored in the file tree. It is attached to the **Releases** section on the right — open the release for the version you want and download `MyPanelSetup-<version>.exe`, a single file with no merging required. Help → Check for updates inside the app also reads the `latest.json` manifest at the repository root, downloads the installer and verifies it automatically, with nothing to do by hand.

The repository contains only these items: `latest.json` (update manifest), `README.md`, `README_EN.md`, `LICENSE`, `screenshots/` (interface screenshots), and `src/` (complete source code). The installer itself lives in the release attachments; no `MyPanelSetup` file appears in the file tree.

## Source code

The `src/` folder contains the complete source code of this program, matching the released installer version one to one. If you want to change something yourself or check what the program actually does, read this source.

## Getting started

1. Open MyPanel and install the versions you need in Runtimes, for example PHP, Nginx and MySQL.
2. Create a site in Sites, filling in the domain, port and site folder.
3. All services and sites are started automatically when the panel opens (or click Start all manually), then open the site in your browser. To let other people or your phone reach a site, click the Public button on its row.

## Update and uninstall

- **Update**: Help → Check for updates; when a new version is found, click Install now and the program downloads, verifies and installs it automatically.
- **Uninstall**: find MyPanel under Windows Settings → Apps → Installed apps and uninstall it. By default, uninstall removes only the program itself and log caches — **site files, installed runtimes, database data and site configuration are all kept**, so they are still there after reinstalling. To wipe all data, run `MyPanelSetup.exe /uninstall /removedata` from the command line.

## FAQ

- **Port already in use**: the default is the standard port 80. If IIS or another program occupies it, change Settings → Nginx external HTTP port to a free port and save, or stop the program using it first.
- **The public address changes every time**: that is how Cloudflare quick tunnels work — each activation gets a new random address. Use your own domain and server if you need a permanent one.
- **The program is still running after closing the window**: this is normal background operation; double-click the tray icon to reopen the window, or right-click the tray icon and choose Exit MyPanel to quit completely.
- **Need more detailed steps**: after installation, open Help → User guide.

---

A more complete user guide is installed with the program and can be opened from Help → User guide.

## Donate

If MyPanel has been helpful to you, welcome to scan a QR code to support the author (Alipay / WeChat Pay). Thank you!

| Alipay | WeChat Pay |
| --- | --- |
| ![Alipay](screenshots/donate-alipay.jpg) | ![WeChat Pay](screenshots/donate-wechat.png) |

## License

Copyright © 2026 luohonen

This program is licensed under the **GNU Affero General Public License v3.0 (AGPL-3.0)**. See [`LICENSE`](LICENSE) at the repository root for the full terms.

Key points:

- You may freely use, modify and distribute it; personal use, internal company use and commercial use are all unrestricted.
- When you distribute this program or a modified version, you must provide the complete source code and keep the original copyright notice and license terms.
- If you offer a modified version to users over a network, section 13 requires you to publish the corresponding complete source code to those users.

AGPL-3.0 is an OSI-approved open source license. If you want to reuse this program's code in your project, simply comply with the AGPL-3.0 terms.

# Agent aYa

An accountant's assistant for 1C:Accounting 3.0 (1C:Бухгалтерия предприятия 3.0), a widely used accounting system in
Russia. A person asks about the infobase in plain words in Claude; agents inside 1C find, on their own schedule,
the work that waits for a person (bank documents without a counterparty or contract, supplier invoices without a tax invoice,
unposted documents) and prepare drafts. Nothing is written to the books without the person's explicit "yes" - in the
confirmation dialog of Claude Code, which shows what changes, or in 1C (the drafts form «Черновики aYa») - and every write leaves a receipt
to roll it back by, as long as 1C still allows the rollback.

The full instructions in Russian: https://github.com/AleChief/agent-aya (README of the repository). The article about the
project: https://infostart.ru/1c/articles/2858221/

## Install

From a terminal (PowerShell) in the project folder, with Claude Code installed (in Claude Desktop the command `/plugin`
typed into the prompt does not add the marketplace):

```
claude plugin marketplace add AleChief/agent-aya --scope project
claude plugin install agent-aya@aya-plugins --scope project
```

To update, in the same folder:

```
claude plugin marketplace update aya-plugins
claude plugin update agent-aya@aya-plugins --scope project
```

The step-by-step test on a demo base: `TESTING.md` of the repository.

## What it needs

Windows, 1C:Enterprise 8.3.27 or newer with 1C:Accounting 3.0 on the same computer, and Claude Code (the Code tab of Claude
Desktop or the terminal). The 1C part is installed from the plugin's folder `install/` (three configuration extensions and an
installer processing), either from Claude ("Install Agent aYa", «Установи Agent aYa») or by hand in 1C.

## What the plugin runs, sends and stores

- **MCP server:** `bridge/aya-bridge.ps1`, started by `powershell.exe`. At start it compiles its own C# sources from the
  same folder with `Add-Type` (.NET Framework of Windows). It downloads and installs nothing.
- **Network:** the bridge listens on `127.0.0.1` only (port 47390 by default), and only while a link to an infobase exists or
  a pairing window is open; it answers only signed requests of a paired infobase. It makes no Internet requests of its own
  (the model passes below go through Claude Code) and sends nothing to its author: there is no telemetry.
- **Processes:** on the person's request to install, update or remove Agent aYa it starts the 1C client with the installer;
  on the request to write the Claude Code policy it starts PowerShell with a Windows administrator prompt (UAC); when the
  person enables model passes of goal agents it starts `claude -p` with a fixed tool list and a budget.
- **Data:** the model receives the answers of 1C with labels in place of personal data (names, personal tax numbers, SNILS,
  phones, e-mails, passports; the user of 1C is named by a label too); the link keys are stored on this computer encrypted
  with Windows DPAPI; the journal of the bridge's calls, without values of the base, is kept in the plugin's data folder.
  The bridge stores no 1C credentials.
- **Privacy policy:** https://github.com/AleChief/agent-aya/blob/main/PRIVACY.md - what is read, sent and stored, and what is not
  replaced with labels.
- **Hooks:** the board pane, the buttons above the prompt and a guard that refuses a confirmation the person did not give.

## Licence

MIT with the Commons Clause (https://github.com/AleChief/agent-aya/blob/main/LICENSE): free to use and change, including in a company and in
services to its clients, and to install unchanged for clients, for a fee as well; a paid modification or adaptation for a client
or a company, selling Agent aYa or a modified version, and hosting it for clients as a paid service need an agreement with the author.

Author: Aleksei Iaskeliainen.

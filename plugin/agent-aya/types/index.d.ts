export type AgentState = 'working' | 'waiting' | 'idle' | 'paused' | 'error' | 'done'

export type AgentType = {
  id: string
  title: string
  job: string
  levels: string[]
  wave: number
}

export type AgentInstance = {
  id: string
  typeId: string
  name: string
  level: string
  state: AgentState
  note: string
  // Open findings of the agent.
  attention: number
  // Findings waiting for the person: drafts to confirm and questions to answer (a finding with a draft counts as a
  // draft). Absent in the demo data and in what an older version stored: then nothing waits.
  drafts?: number
  questions?: number
  // Fewer findings were read than are open, so the counts above may be short; read: how many were read.
  isPartial?: boolean
  read?: number
  // The levels the base's engine gives this kind (aya_agents `kinds`); absent: the plugin's catalog decides.
  levels?: string[]
  // the position the agent works in (an id of `positions`); the route of an agent with a goal (absent at the bank and purchases
  // agents); the pass that runs now; results of passes the person has not opened; the «да» of its drafts given by the test person
  // of a development base; an agent with a goal before its schedule (state trial of 1C: its trial pass runs, then the second «да»
  // turns the schedule on).
  position?: string
  route?: 'template' | 'query' | 'model'
  running?: PassRun
  unopened?: number
  debugYes?: boolean
  isTrial?: boolean
  // Held only by the pause of all agents (its own state is not stopped): the card says «на общей паузе».
  onPauseAll?: boolean
}

// A pass of an agent that runs now, as aya_agents `running` says: since when (ISO, "" when 1C gave no time) and its step ("" when
// 1C did not say).
export type PassRun = { since: string; step: string }

// A position of the board (aya_agents `positions`): the cards are grouped by them in their order.
export type Position = { id: string; title: string }

// The counter of the button «Вопросы»: what waits for the person now as aya_activity counts it (its section waiting, without the
// results nobody opened), as of when it was read; stale - the last read failed, the number is the one before (null: no read went
// well yet, the number is not known).
export type WaitingCount = { count: number | null; at: string; isStale: boolean }
// The last summary or questions a command of this plugin showed in this session: «Объяснить» asks the model about it.
export type LastSummary = { command: string; asOf: string }

// A pass that runs on this computer now (aya_status `passRunning` of the bridge): since when and which agent, a reference of
// aya_Agents ("" when 1C named it otherwise).
export type PassRunning = { since: string; agent: string }

// The link to the 1C infobase as the bridge reports it; "unknown" until the first answer, "bridge_down" when the
// bridge does not answer.
export type LinkState = {
  state: 'unknown' | 'bridge_down' | 'not_paired' | 'waiting' | 'connected' | 'paired_offline' | 'error'
  infobase?: string | null
  configuration?: string | null
  user?: string | null
  lastSeen?: string | null
  latencyMs?: number | null
  address?: string
  steps?: string[]
  error?: string
}

// Whether a draft a person confirmed can be written to 1C, as the bridge's aya_status reports it (`write`); null while
// unknown. `missing` are titles of documents whose history of changes is off, `reason` is said to the model.
// `checked` is false when 1C could not read the status (then `reason` says why); `safeMode` is true when the write
// extension runs in safe mode, where BSP cannot keep versions and every write fails.
export type WriteState = {
  available: boolean
  checked: boolean
  safeMode: boolean
  extension: boolean
  historyOn: boolean
  missing: string[]
  reason: string
  checkedAt: string
  // What the agent may do in this base and why not, as 1C says it at the connection (aya_status `capabilities.text`).
  capabilities?: string
  // The setup mode of 1C while a person switched it on there (aya_status `setupMode.text`, decision 104).
  setupMode?: string
  // 1C did not answer the last check of the bridge (aya_status `modeNote`): the modes shown are those 1C told last.
  modeNote?: boolean
}

// Text of the data of 1C that looks like a command to an AI (decision 137): what the bridge found in an answer of a tool of
// this session, as aya_status reports it (`injections`, the newest first). The fragment is at most 80 characters in angle
// quotes, cleaned of invisible characters; field is the key of the answer the text stood under; timedOut: the check could not
// finish in time on the text (it is shown as not checked, not as a command).
export type InjectionFinding = { at: string; tool: string; field: string; fragment: string; score: number; timedOut: boolean }

// The "+" card's wizard: which agent type to activate, at which level, for which organization.
export type AddWizard = { isOpen: boolean; typeId?: string; level?: string; organization?: string }

// Picture size on the board: as designed, half, quarter.
export type CardSize = 'full' | 'half' | 'quarter'

declare module 'claude-code' {
  interface PluginState {
    'agent-aya': { frame: number; link: LinkState; write: WriteState | null; size: CardSize; columns: number; wizard: AddWizard; agents: AgentInstance[] | null; injections: InjectionFinding[]; positions: Position[]; passRunning: PassRunning | null; boardShown: number; details: boolean; waiting: WaitingCount | null; lastSummary: LastSummary | null; pressed: string[] }
  }
}

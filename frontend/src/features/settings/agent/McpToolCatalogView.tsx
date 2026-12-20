import { useState, type ReactNode } from 'react'
import { AlertTriangle, CheckCircle2, ChevronDown, ChevronRight, Info } from 'lucide-react'
import { Chip } from '../../../components'
import type { AgentConfigPreviewMcpTools, AgentMcpToolDescriptor } from './OverviewPreviewApi'

function McpToolDetail({ tool }: { tool: AgentMcpToolDescriptor }) {
  const readsData = tool.readsData || tool.description || 'Read-only data provided through the KanbanShift MCP proxy.'
  const scope = tool.scope || 'Read-only via KanbanShift MCP proxy; outputs are redacted and wrapped as untrusted data.'
  const whenUsed = tool.whenUsed || 'Agents call this tool when they need read-only context for the current task.'
  const params = tool.parameters ?? []

  return (
    <div
      role="region"
      aria-label={`Explanation for ${tool.name}`}
      className="mt-2 flex flex-col gap-2 rounded-card border border-border bg-card p-3 text-[13px]"
    >
      <div className="flex flex-col gap-0.5">
        <span className="text-[12px] font-semibold text-muted-foreground">What it reads</span>
        <p className="text-foreground">{readsData}</p>
      </div>

      <div className="flex flex-col gap-1">
        <span className="text-[12px] font-semibold text-muted-foreground">Parameters</span>
        {params.length === 0 ? (
          <p className="text-muted-foreground">No parameters — automatically scoped to the active session.</p>
        ) : (
          <ul className="flex flex-col gap-1">
            {params.map((param) => (
              <li key={param.name} className="flex flex-wrap items-baseline gap-1.5 text-[12.5px]">
                <code className="font-mono text-foreground">{param.name}</code>
                <span className="font-mono text-[12px] text-muted-foreground">({param.type})</span>
                <span className="text-[12px] text-muted-foreground">{param.required ? 'required' : 'optional'}</span>
                <span className="text-muted-foreground">— {param.description}</span>
              </li>
            ))}
          </ul>
        )}
      </div>

      <div className="flex flex-col gap-0.5">
        <span className="text-[12px] font-semibold text-muted-foreground">Scope</span>
        <p className="text-muted-foreground">{scope}</p>
      </div>

      <div className="flex flex-col gap-0.5">
        <span className="text-[12px] font-semibold text-muted-foreground">When agents use it</span>
        <p className="text-muted-foreground">{whenUsed}</p>
      </div>

      {tool.availabilityNote && (
        <p className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
          {tool.available === false ? (
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
          ) : (
            <Info aria-hidden="true" className="size-3.5 shrink-0 text-primary" />
          )}
          <span>{tool.availabilityNote}</span>
        </p>
      )}
    </div>
  )
}

export function McpToolGroup({
  title,
  tools,
  emptyText,
  statusChip,
  selectedTool,
  onToggleTool,
}: {
  title: string
  tools: readonly AgentMcpToolDescriptor[]
  emptyText: string
  statusChip?: ReactNode
  selectedTool: string | null
  onToggleTool: (name: string) => void
}) {
  return (
    <section aria-label={title} className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <h4 className="text-[13px] font-semibold text-muted-foreground">{title}</h4>
          <span className="font-mono text-[12.5px] text-muted-foreground">{tools.length}</span>
        </div>
        {statusChip}
      </div>

      {tools.length === 0 ? (
        <p className="text-[13px] text-muted-foreground">{emptyText}</p>
      ) : (
        <ul className="flex flex-col gap-1.5">
          {tools.map((tool) => {
            const expanded = selectedTool === tool.name
            return (
              <li key={tool.name} className="flex flex-col">
                <button
                  type="button"
                  aria-expanded={expanded}
                  onClick={() => onToggleTool(tool.name)}
                  className={`flex w-full cursor-pointer items-start gap-2 rounded-input border px-2.5 py-2 text-left transition-colors duration-150 ease-out hover:bg-muted/70 ${
                    expanded ? 'border-primary bg-card shadow-card' : 'border-transparent bg-transparent'
                  }`}
                >
                  {expanded ? (
                    <ChevronDown aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-primary" />
                  ) : (
                    <ChevronRight aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-muted-foreground" />
                  )}
                  <span className="flex min-w-0 flex-1 flex-col gap-0.5 text-[13px]">
                    <span className="flex flex-wrap items-center gap-2">
                      <code className="font-mono text-[12.5px] font-medium text-foreground">{tool.name}</code>
                      {tool.available === false && !statusChip && (
                        <Chip tone="warning" icon={AlertTriangle}>
                          Unavailable
                        </Chip>
                      )}
                    </span>
                    {tool.description && <span className="text-muted-foreground">{tool.description}</span>}
                  </span>
                </button>
                {expanded && <McpToolDetail tool={tool} />}
              </li>
            )
          })}
        </ul>
      )}
    </section>
  )
}

/**
 * Clickable catalog of every MCP tool exposed by KanbanShift's proxy:
 * KanbanShift artifact tools, allowlisted Jira/Confluence read tools (with availability status),
 * and trusted project MCP read tools. Clicking any tool reveals a plain-English explanation.
 */
export function McpToolCatalogGroups({
  mcpTools,
  showDisconnectedJiraTools = true,
}: {
  mcpTools: AgentConfigPreviewMcpTools
  showDisconnectedJiraTools?: boolean
}) {
  const [selectedTool, setSelectedTool] = useState<string | null>(null)

  const toggleTool = (name: string) => {
    setSelectedTool((prev) => (prev === name ? null : name))
  }

  const jiraTools = mcpTools.jiraConnected || showDisconnectedJiraTools ? mcpTools.jira : []

  return (
    <div className="flex flex-col gap-3">
      <McpToolGroup
        title="KanbanShift tools"
        tools={mcpTools.kanbanshift}
        emptyText="No KanbanShift MCP tools granted for this step."
        selectedTool={selectedTool}
        onToggleTool={toggleTool}
      />

      <McpToolGroup
        title="Jira tools"
        tools={jiraTools}
        emptyText={
          mcpTools.jiraConnected
            ? 'No allowlisted Jira read tools available.'
            : 'Jira is unavailable because Atlassian is not connected. Connect Jira in Settings to enable read-only Jira tools.'
        }
        statusChip={
          mcpTools.jiraConnected ? (
            <Chip tone="success" icon={CheckCircle2}>
              Connected
            </Chip>
          ) : (
            <Chip tone="warning" icon={AlertTriangle}>
              Unavailable
            </Chip>
          )
        }
        selectedTool={selectedTool}
        onToggleTool={toggleTool}
      />

      <McpToolGroup
        title="Project read tools"
        tools={mcpTools.project}
        emptyText="No trusted project read tools enabled."
        selectedTool={selectedTool}
        onToggleTool={toggleTool}
      />
    </div>
  )
}

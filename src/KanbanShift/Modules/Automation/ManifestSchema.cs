namespace KanbanShift.Modules.Automation;

/// <summary>
/// Canonical JSON Schema for <c>.kanbanshift/</c> repository manifests, kept byte-identical to
/// <c>docs/schema/kanbanshift.schema.json</c> (verified by <c>RepositoryManifestsTests</c>) so single-file
/// releases serve <c>GET /api/agent-config/schema</c> without external files (D31).
/// </summary>
internal static class ManifestSchema
{
    public const string Json = """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "$id": "https://kanbanshift.dev/schema/kanbanshift.schema.json",
          "title": "KanbanShift Repository Manifests",
          "description": "Shared JSON Schema for repository-level KanbanShift manifest suggestions under .kanbanshift/. Manifests are review-only suggestions and never execute until explicitly trusted by the user.",
          "oneOf": [
            { "$ref": "#/$defs/hooksManifest" },
            { "$ref": "#/$defs/verificationManifest" },
            { "$ref": "#/$defs/permissionsManifest" },
            { "$ref": "#/$defs/mcpManifest" },
            { "$ref": "#/$defs/skillFrontmatter" }
          ],
          "$defs": {
            "ruleName": {
              "type": "string",
              "pattern": "^[a-zA-Z][a-zA-Z0-9_-]{0,63}$",
              "description": "Safe identifier starting with a letter and containing only letters, digits, hyphens, or underscores (max 64 characters).",
              "examples": ["my-skill", "preflight", "getOrders"]
            },
            "workflowStep": {
              "type": "string",
              "enum": [
                "backlog",
                "explain",
                "plan",
                "planReview",
                "implement",
                "testing",
                "codeReview",
                "done"
              ]
            },
            "workflowStepScope": {
              "oneOf": [
                { "const": "*" },
                { "$ref": "#/$defs/workflowStep" }
              ],
              "default": "*"
            },
            "provider": {
              "type": "string",
              "enum": ["claudeCode", "codex", "geminiCli"]
            },
            "hookEvent": {
              "type": "string",
              "enum": [
                "BeforeTicketStart",
                "BeforeWorkflowStart",
                "AfterWorkflowComplete",
                "BeforeStepStart",
                "AfterStepComplete",
                "BeforeAgentStart",
                "AfterAgentResponse",
                "OnPlanRejected",
                "OnCodeRejected",
                "OnReworkRequested",
                "BeforeTesting",
                "AfterTesting",
                "OnError",
                "OnSessionCancelled"
              ]
            },
            "skillFrontmatter": {
              "type": "object",
              "description": "YAML frontmatter metadata for .kanbanshift/skills/<name>.md files.",
              "additionalProperties": false,
              "properties": {
                "name": {
                  "$ref": "#/$defs/ruleName"
                },
                "description": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 160,
                  "description": "Single-line summary included in the bounded skill catalog brief (D24).",
                  "examples": ["Check error handling and edge cases for ABC services."]
                },
                "steps": {
                  "description": "Workflow steps where this skill applies, or '*' for all steps.",
                  "oneOf": [
                    { "const": "*" },
                    {
                      "type": "array",
                      "minItems": 1,
                      "maxItems": 8,
                      "uniqueItems": true,
                      "items": { "$ref": "#/$defs/workflowStep" }
                    }
                  ],
                  "default": "*"
                },
                "providers": {
                  "description": "Agent providers where this skill applies, or '*' for all providers.",
                  "oneOf": [
                    { "const": "*" },
                    {
                      "type": "array",
                      "minItems": 1,
                      "maxItems": 3,
                      "uniqueItems": true,
                      "items": { "$ref": "#/$defs/provider" }
                    }
                  ],
                  "default": "*"
                }
              },
              "examples": [
                {
                  "description": "Verify error handling and null guards in ABC services.",
                  "steps": ["implement", "codeReview"],
                  "providers": ["claudeCode", "codex"]
                }
              ]
            },
            "hookEntry": {
              "type": "object",
              "description": "One lifecycle hook suggestion in .kanbanshift/hooks.json (D25). Provide either 'command' or 'script': true (never both).",
              "additionalProperties": false,
              "required": ["name", "event"],
              "properties": {
                "name": { "$ref": "#/$defs/ruleName" },
                "event": { "$ref": "#/$defs/hookEvent" },
                "step": { "$ref": "#/$defs/workflowStepScope" },
                "command": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 16000,
                  "description": "Allowed inline command without shell chaining or credentials.",
                  "examples": ["git status --short", "dotnet test"]
                },
                "script": {
                  "type": "boolean",
                  "default": false,
                  "description": "When true, reads a single allowed inline command from .kanbanshift/<name>.cmd."
                },
                "timeout": {
                  "type": "integer",
                  "minimum": 1,
                  "maximum": 300,
                  "default": 60
                },
                "order": {
                  "type": "integer",
                  "minimum": 0,
                  "maximum": 999,
                  "default": 10
                },
                "blocking": {
                  "type": "boolean",
                  "default": false,
                  "description": "Allowed only on Before* lifecycle events."
                },
                "repoRoot": {
                  "type": "boolean",
                  "default": false,
                  "description": "Run in the project repository root instead of the ticket workspace."
                }
              },
              "oneOf": [
                {
                  "required": ["command"],
                  "properties": {
                    "script": { "const": false }
                  }
                },
                {
                  "required": ["script"],
                  "properties": {
                    "script": { "const": true }
                  },
                  "not": { "required": ["command"] }
                }
              ]
            },
            "hooksManifest": {
              "description": "Schema for .kanbanshift/hooks.json (array of hooks, or object with a 'hooks' array; max 32 entries).",
              "oneOf": [
                {
                  "type": "array",
                  "maxItems": 32,
                  "items": { "$ref": "#/$defs/hookEntry" }
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["hooks"],
                  "properties": {
                    "hooks": {
                      "type": "array",
                      "maxItems": 32,
                      "items": { "$ref": "#/$defs/hookEntry" }
                    }
                  }
                }
              ],
              "examples": [
                [
                  {
                    "name": "status",
                    "event": "BeforeStepStart",
                    "step": "*",
                    "command": "git status --short",
                    "timeout": 60,
                    "order": 10,
                    "blocking": false,
                    "repoRoot": false
                  }
                ]
              ]
            },
            "verificationCommand": {
              "type": "object",
              "description": "One project verification command suggestion in .kanbanshift/verification.json (D10).",
              "additionalProperties": false,
              "required": ["name", "command"],
              "properties": {
                "name": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 80,
                  "examples": ["Unit tests", "Lint"]
                },
                "command": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 2000,
                  "examples": ["npm test", "dotnet test"]
                },
                "cwd": {
                  "type": "string",
                  "default": "",
                  "description": "Optional workspace-relative subfolder (no '..' or rooted paths).",
                  "examples": ["web"]
                },
                "timeoutSeconds": {
                  "type": "integer",
                  "minimum": 5,
                  "maximum": 7200,
                  "default": 600
                },
                "required": {
                  "type": "boolean",
                  "default": true
                }
              }
            },
            "verificationManifest": {
              "type": "object",
              "description": "Schema for .kanbanshift/verification.json (max 32 commands).",
              "additionalProperties": false,
              "required": ["commands"],
              "properties": {
                "commands": {
                  "type": "array",
                  "maxItems": 32,
                  "items": { "$ref": "#/$defs/verificationCommand" }
                }
              },
              "examples": [
                {
                  "commands": [
                    {
                      "name": "Unit tests",
                      "command": "npm test",
                      "timeoutSeconds": 600,
                      "required": true
                    }
                  ]
                }
              ]
            },
            "permissionRule": {
              "type": "object",
              "description": "One custom project permission rule suggestion in .kanbanshift/permissions.json (D15). Built-in D15 deny rules can never be overridden.",
              "additionalProperties": false,
              "required": ["decision", "kind", "pattern"],
              "properties": {
                "decision": {
                  "type": "string",
                  "enum": ["allow", "deny"]
                },
                "kind": {
                  "type": "string",
                  "enum": ["command", "tool"]
                },
                "pattern": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 500,
                  "description": "Normalized command prefix (trailing '*' optional) or single tool name; '*' alone is forbidden.",
                  "examples": ["npm run lint", "webfetch"]
                }
              }
            },
            "permissionsManifest": {
              "type": "object",
              "description": "Schema for .kanbanshift/permissions.json (max 32 rules).",
              "additionalProperties": false,
              "required": ["rules"],
              "properties": {
                "rules": {
                  "type": "array",
                  "maxItems": 32,
                  "items": { "$ref": "#/$defs/permissionRule" }
                }
              },
              "examples": [
                {
                  "rules": [
                    {
                      "decision": "allow",
                      "kind": "command",
                      "pattern": "npm run lint"
                    },
                    {
                      "decision": "deny",
                      "kind": "tool",
                      "pattern": "webfetch"
                    }
                  ]
                }
              ]
            },
            "mcpToolDefinition": {
              "description": "HTTPS or loopback HTTP MCP endpoint URL (without credentials, query, fragment, or atlassian.com host) and optional timeout.",
              "oneOf": [
                {
                  "type": "string",
                  "format": "uri",
                  "examples": ["https://example.invalid/mcp"]
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["endpoint"],
                  "properties": {
                    "endpoint": {
                      "type": "string",
                      "format": "uri",
                      "examples": ["https://example.invalid/mcp"]
                    },
                    "timeout": {
                      "type": "integer",
                      "minimum": 1,
                      "maximum": 300,
                      "default": 60
                    }
                  }
                }
              ]
            },
            "mcpTool": {
              "type": "object",
              "description": "One read-only project MCP tool suggestion in .kanbanshift/mcp.json (D14). Name must start with get, list, search, or read.",
              "additionalProperties": false,
              "required": ["name", "definition"],
              "properties": {
                "name": {
                  "type": "string",
                  "maxLength": 64,
                  "pattern": "^([gG][eE][tT]|[lL][iI][sS][tT]|[sS][eE][aA][rR][cC][hH]|[rR][eE][aA][dD])[a-zA-Z0-9_-]*$",
                  "examples": ["getOrders", "listCatalog"]
                },
                "description": {
                  "type": "string",
                  "maxLength": 200,
                  "examples": ["Read order summaries for ABC."]
                },
                "definition": {
                  "$ref": "#/$defs/mcpToolDefinition"
                }
              }
            },
            "mcpManifest": {
              "type": "object",
              "description": "Schema for .kanbanshift/mcp.json (max 32 tools).",
              "additionalProperties": false,
              "required": ["tools"],
              "properties": {
                "tools": {
                  "type": "array",
                  "maxItems": 32,
                  "items": { "$ref": "#/$defs/mcpTool" }
                }
              },
              "examples": [
                {
                  "tools": [
                    {
                      "name": "getOrders",
                      "description": "Read order summaries for ABC.",
                      "definition": {
                        "endpoint": "https://example.invalid/mcp",
                        "timeout": 60
                      }
                    }
                  ]
                }
              ]
            }
          }
        }
        """;
}

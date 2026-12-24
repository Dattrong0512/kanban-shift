using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Modules.Automation;
using KanbanShift.Modules.BrowserQa;
using KanbanShift.Modules.FormalVerification;
using KanbanShift.Modules.Git;
using KanbanShift.Modules.IssueTracking;
using KanbanShift.Modules.McpProxy;
using KanbanShift.Modules.Memory;
using KanbanShift.Modules.Onboarding;
using KanbanShift.Modules.Projects;
using KanbanShift.Modules.Providers;
using KanbanShift.Modules.Sessions;
using KanbanShift.Modules.Terminals;
using KanbanShift.Modules.Tickets;
using KanbanShift.Modules.Usage;
using KanbanShift.Modules.Workflow;

namespace KanbanShift;

/// <summary>The feature modules of kanban-shift.exe (D21), in registration order.</summary>
public static class AppModules
{
    public static IReadOnlyList<IAppModule> All() =>
    [
        new GitModule(),
        new IssueTrackingModule(),
        new TicketsModule(),
        new McpProxyModule(),
        new ProvidersModule(),
        new SessionsModule(),
        new TerminalsModule(),
        new AutomationModule(),
        new MemoryModule(),
        // Before Workflow: a removed ticket's run ends before its evidence files are deleted.
        new FormalVerificationModule(),
        new BrowserQaModule(),
        new WorkflowModule(),
        new ProjectsModule(),
        new OnboardingModule(),
        new UsageModule(),
    ];
}

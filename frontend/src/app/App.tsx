import { lazy, Suspense, useEffect, useMemo, useState } from 'react'
import { api } from '../lib/api'
import { useTabReturnRefresh } from '../lib/useTabReturnRefresh'
import { AppShell } from './AppShell'
import { SignInRequired } from './SignInRequired'
import { bootstrapAuth, logout, type AuthState } from '../lib/auth'
import { getLaunch, listProjects, markProjectOpened, removeProject } from '../features/projects/projectApi'
import { useRestartingUpdateVersion } from '../features/system/useAppUpdate'
import { Realtime, RealtimeContext, useConnectionStatus } from '../lib/realtime'
import type { Project } from '../lib/types'

const LazyOnboarding = lazy(() => import('../features/onboarding/Onboarding').then((m) => ({ default: m.Onboarding })))

const CURRENT_KEY = 'kanbanshift.currentProject'

function readCurrent() {
  try {
    return localStorage.getItem(CURRENT_KEY)
  } catch {
    return null
  }
}

export function App() {
  const [auth, setAuth] = useState<AuthState | 'loading' | 'error'>('loading')
  const [projects, setProjects] = useState<Project[] | null>(null)
  const [screen, setScreen] = useState<'onboarding' | 'workspace'>('workspace')
  const [addingFromWorkspace, setAddingFromWorkspace] = useState(false)
  const [currentId, setCurrentId] = useState<string | null>(readCurrent)

  useEffect(() => {
    let cancelled = false

    bootstrapAuth()
      .then((s) => {
        if (!cancelled) {
          setAuth(s)
        }
      })
      .catch(() => {
        if (!cancelled) {
          setAuth('error')
        }
      })

    return () => {
      cancelled = true
    }
  }, [])

  useTabReturnRefresh(() => {
    void api<void>('/api/providers/recheck', { method: 'POST' }).catch(() => {
      // Background checks retry on the next focus or sign-in change.
    })
  }, auth === 'authenticated')

  // Defer CLI probes until the onboarding screen mounts.
  useEffect(() => {
    if (auth !== 'authenticated') {
      return undefined
    }

    let cancelled = false

    Promise.all([listProjects(), getLaunch()])
      .then(([list, onboarding]) => {
        if (cancelled) {
          return
        }

        setProjects(list)
        const suggestion = onboarding.pendingProject

        if (suggestion?.alreadyAdded && suggestion.existingProjectId) {
          setCurrentId(suggestion.existingProjectId)
        }

        setScreen(list.length === 0 || (suggestion?.repoRoot && !suggestion.alreadyAdded) ? 'onboarding' : 'workspace')
      })
      .catch(() => {
        if (!cancelled) {
          setAuth('error')
        }
      })

    return () => {
      cancelled = true
    }
  }, [auth])

  useEffect(() => {
    try {
      if (currentId) {
        localStorage.setItem(CURRENT_KEY, currentId)
      }
    } catch {
      /* storage disabled */
    }
  }, [currentId])

  const rt = useMemo(() => (auth === 'authenticated' ? new Realtime() : null), [auth])

  useEffect(() => {
    if (!rt) {
      return undefined
    }

    void rt.start()
    return () => {
      void rt.stop()
    }
  }, [rt])

  const connection = useConnectionStatus(rt)
  const restartingToVersion = useRestartingUpdateVersion()

  const current = projects?.find((p) => p.id === currentId) ?? projects?.[0] ?? null

  const selectProject = (id: string) => {
    setCurrentId(id)
    void markProjectOpened(id).catch(() => undefined)
  }

  if (auth === 'loading' || (auth === 'authenticated' && projects === null)) {
    return <div className="flex h-full items-center justify-center text-muted-foreground">Loading…</div>
  }

  if (auth === 'error') {
    return <div className="flex h-full items-center justify-center text-danger">Cannot reach the KanbanShift server.</div>
  }

  if (auth === 'unauthenticated' || connection === 'unauthorized') {
    return <SignInRequired updatedToVersion={restartingToVersion} />
  }

  if (screen === 'onboarding') {
    return (
      <RealtimeContext.Provider value={rt}>
        <Suspense fallback={<div className="flex h-full items-center justify-center text-muted-foreground">Loading…</div>}>
          <LazyOnboarding
            projects={projects ?? []}
            realtime={rt}
            fromWorkspace={addingFromWorkspace}
            onProjectAdded={(p) => {
              setProjects((list) => [p, ...(list ?? []).filter((x) => x.id !== p.id)])
              setCurrentId(p.id)
            }}
            onLaunch={() => {
              setAddingFromWorkspace(false)
              setScreen('workspace')
            }}
            onCancel={
              addingFromWorkspace
                ? () => {
                    setAddingFromWorkspace(false)
                    setScreen('workspace')
                  }
                : undefined
            }
          />
        </Suspense>
      </RealtimeContext.Provider>
    )
  }

  return (
    <RealtimeContext.Provider value={rt}>
      <AppShell
        connection={connection}
        projects={projects ?? []}
        currentProject={current}
        onSelectProject={selectProject}
        onAddProject={() => {
          setAddingFromWorkspace(true)
          setScreen('onboarding')
        }}
        onRemoveProject={async (id) => {
          await removeProject(id)
          setProjects((list) => (list ?? []).filter((p) => p.id !== id))

          if (currentId === id) {
            setCurrentId(null)
          }
        }}
        onLogout={() => {
          setAddingFromWorkspace(false)
          void logout().finally(() => setAuth('unauthenticated'))
        }}
        realtime={rt}
      />
    </RealtimeContext.Provider>
  )
}

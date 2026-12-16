import { useState } from 'react'
import { fireEvent, render, screen } from '@testing-library/react'
import { CheckCircle2, Settings, XCircle } from 'lucide-react'
import { describe, expect, it, vi } from 'vitest'
import { Button, Card, CardHeader, CardTitle, Chip, Disclosure, FIELD_INPUT_CLASS, Field, TabPanel, Tabs, type TabItem } from './index'

describe('Button', () => {
  it('renders primary, secondary, and ghost pill buttons at 36px height', () => {
    const onClick = vi.fn()
    render(
      <div>
        <Button variant="primary" onClick={onClick}>
          Save changes
        </Button>
        <Button variant="secondary">Cancel</Button>
        <Button variant="ghost" disabled>
          Reset
        </Button>
      </div>,
    )

    const primary = screen.getByRole('button', { name: 'Save changes' })
    expect(primary).toHaveAttribute('type', 'button')
    expect(primary).toHaveClass('h-9', 'rounded-pill', 'bg-primary', 'text-primary-foreground')
    fireEvent.click(primary)
    expect(onClick).toHaveBeenCalledOnce()

    const secondary = screen.getByRole('button', { name: 'Cancel' })
    expect(secondary).toHaveClass('h-9', 'rounded-pill', 'bg-card')

    const ghost = screen.getByRole('button', { name: 'Reset' })
    expect(ghost).toBeDisabled()
  })

  it('requires aria-label on icon buttons and supplies a matching tooltip title', () => {
    render(
      <div>
        <Button variant="icon" aria-label="Open settings">
          <Settings aria-hidden="true" className="size-4" />
        </Button>
        <Button variant="icon" aria-label="Configure" title="Configure settings">
          <Settings aria-hidden="true" className="size-4" />
        </Button>
      </div>,
    )

    const defaultTooltip = screen.getByRole('button', { name: 'Open settings' })
    expect(defaultTooltip).toHaveAttribute('title', 'Open settings')
    expect(defaultTooltip).toHaveClass('h-9', 'w-9', 'rounded-pill')

    const customTooltip = screen.getByRole('button', { name: 'Configure' })
    expect(customTooltip).toHaveAttribute('title', 'Configure settings')
  })
})

describe('Chip', () => {
  it('renders a pill with status-coloured icon and ink-coloured text', () => {
    const { container } = render(
      <div>
        <Chip tone="success" icon={CheckCircle2}>
          Passed
        </Chip>
        <Chip tone="danger" icon={XCircle}>
          Failed
        </Chip>
      </div>,
    )

    const passedText = screen.getByText('Passed')
    const passedChip = passedText.closest('span.rounded-pill')
    expect(passedChip).toHaveClass('rounded-pill', 'text-foreground')

    const icons = container.querySelectorAll('svg')
    expect(icons).toHaveLength(2)
    expect(icons[0]).toHaveAttribute('aria-hidden', 'true')
    expect(icons[0]).toHaveClass('text-success')
    expect(icons[1]).toHaveClass('text-danger')
  })
})

describe('Field', () => {
  it('links an always-visible label, hint, and inline error to the input control', () => {
    render(
      <Field label="Project path" hint="Point to a Git repository." error="Folder does not exist." required>
        <input className={FIELD_INPUT_CLASS} />
      </Field>,
    )

    const input = screen.getByLabelText(/Project path/)
    expect(input).toHaveAttribute('aria-invalid', 'true')
    expect(input).toHaveAccessibleDescription('Point to a Git repository. Folder does not exist.')
    expect(screen.getByRole('alert')).toHaveTextContent('Folder does not exist.')
  })

  it('supports render-prop children with control ARIA attributes', () => {
    render(
      <Field id="branch-name" label="Branch name" error="Invalid branch name.">
        {(props) => <input {...props} className={FIELD_INPUT_CLASS} />}
      </Field>,
    )

    const input = screen.getByLabelText('Branch name')
    expect(input).toHaveAttribute('id', 'branch-name')
    expect(input).toHaveAttribute('aria-invalid', 'true')
    expect(input).toHaveAccessibleDescription('Invalid branch name.')
    expect(FIELD_INPUT_CLASS).toContain('placeholder:text-muted-foreground')
  })
})

describe('Tabs', () => {
  function DemoTabs() {
    const [tab, setTab] = useState<'providers' | 'appearance' | 'diagnostics'>('providers')
    const items: readonly [TabItem<'providers'>, TabItem<'appearance'>, TabItem<'diagnostics'>] = [
      { id: 'providers', label: 'Providers', badge: 2 },
      { id: 'appearance', label: 'Appearance', disabled: true },
      { id: 'diagnostics', label: 'Diagnostics' },
    ]

    return (
      <div>
        <Tabs label="Settings sections" items={items} value={tab} onChange={setTab} idPrefix="settings" />
        <TabPanel idPrefix="settings" tabId="providers" active={tab === 'providers'}>
          Providers panel
        </TabPanel>
        <TabPanel idPrefix="settings" tabId="appearance" active={tab === 'appearance'}>
          Appearance panel
        </TabPanel>
        <TabPanel idPrefix="settings" tabId="diagnostics" active={tab === 'diagnostics'}>
          Diagnostics panel
        </TabPanel>
      </div>
    )
  }

  it('supports keyboard navigation, skips disabled tabs, and marks the active tab with a primary underline', () => {
    render(<DemoTabs />)

    const providersTab = screen.getByRole('tab', { name: /Providers/ })
    const diagnosticsTab = screen.getByRole('tab', { name: 'Diagnostics' })

    expect(providersTab).toHaveAttribute('aria-selected', 'true')
    expect(providersTab).toHaveAttribute('tabindex', '0')
    expect(providersTab).toHaveClass('border-b-2', 'border-primary')
    expect(diagnosticsTab).toHaveAttribute('tabindex', '-1')
    expect(screen.getByRole('tabpanel')).toHaveTextContent('Providers panel')

    providersTab.focus()
    fireEvent.keyDown(providersTab, { key: 'ArrowRight' })

    expect(diagnosticsTab).toHaveAttribute('aria-selected', 'true')
    expect(diagnosticsTab).toHaveFocus()
    expect(screen.getByRole('tabpanel')).toHaveTextContent('Diagnostics panel')

    fireEvent.keyDown(diagnosticsTab, { key: 'Home' })
    expect(providersTab).toHaveAttribute('aria-selected', 'true')
    expect(providersTab).toHaveFocus()

    fireEvent.keyDown(providersTab, { key: 'End' })
    expect(diagnosticsTab).toHaveAttribute('aria-selected', 'true')
    expect(diagnosticsTab).toHaveFocus()
  })

  it('rejects more than 3 tabs at runtime', () => {
    const fourTabs = [
      { id: 'a', label: 'A' },
      { id: 'b', label: 'B' },
      { id: 'c', label: 'C' },
      { id: 'd', label: 'D' },
    ] as unknown as readonly [TabItem<string>]

    expect(() => render(<Tabs label="Too many" items={fourTabs} value="a" onChange={() => undefined} />)).toThrow('at most 3 tabs')
  })
})

describe('Card', () => {
  it('renders surface, selected, and dragging states with optional serif heading', () => {
    render(
      <div>
        <Card as="section" aria-label="Summary card" selected>
          <CardHeader>
            <CardTitle serif>Workspace overview</CardTitle>
          </CardHeader>
        </Card>
        <Card data-testid="drag-card" dragging>
          Dragging item
        </Card>
      </div>,
    )

    const selectedCard = screen.getByRole('region', { name: 'Summary card' })
    expect(selectedCard).toHaveClass('rounded-card', 'border-primary', 'shadow-card', 'inset-shadow-[2px_0_0_var(--primary)]')

    const title = screen.getByRole('heading', { name: 'Workspace overview' })
    expect(title).toHaveClass('font-serif', 'font-medium')

    const dragCard = screen.getByTestId('drag-card')
    expect(dragCard).toHaveClass('shadow-card-drag')
  })
})

describe('Disclosure', () => {
  it('toggles visibility and updates aria-expanded in uncontrolled mode', () => {
    render(
      <Disclosure title="Advanced options" summary="2 settings">
        <p>Hidden details</p>
      </Disclosure>,
    )

    const trigger = screen.getByRole('button', { name: /Advanced options/ })
    expect(trigger).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText('Hidden details')).not.toBeInTheDocument()

    fireEvent.click(trigger)
    expect(trigger).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByRole('region', { name: /Advanced options/ })).toHaveTextContent('Hidden details')

    fireEvent.click(trigger)
    expect(trigger).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText('Hidden details')).not.toBeInTheDocument()
  })

  it('respects controlled open state and invokes onOpenChange', () => {
    const onOpenChange = vi.fn()
    render(
      <Disclosure title="Runtime details" open onOpenChange={onOpenChange}>
        <p>Visible content</p>
      </Disclosure>,
    )

    const trigger = screen.getByRole('button', { name: 'Runtime details' })
    expect(trigger).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText('Visible content')).toBeInTheDocument()

    fireEvent.click(trigger)
    expect(onOpenChange).toHaveBeenCalledWith(false)
  })
})

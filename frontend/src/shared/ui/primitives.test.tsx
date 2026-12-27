import { useState } from 'react'
import { fireEvent, render, screen } from '@testing-library/react'
import { CheckCircle2, Settings, XCircle } from 'lucide-react'
import { describe, expect, it, vi } from 'vitest'
import { FullAccessConfirmDialog } from './FullAccessConfirmDialog'
import { Button, Card, CardHeader, CardTitle, Chip, Disclosure, FIELD_INPUT_CLASS, Field, TabPanel, Tabs, type TabItem } from './index'

describe('Button', () => {
  it('renders primary, secondary, and ghost buttons at 32px height', () => {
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
    expect(primary).toHaveClass('h-8', 'rounded-control', 'bg-primary', 'text-primary-foreground')
    fireEvent.click(primary)
    expect(onClick).toHaveBeenCalledOnce()

    const secondary = screen.getByRole('button', { name: 'Cancel' })
    expect(secondary).toHaveClass('h-8', 'rounded-control', 'bg-card')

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
    expect(defaultTooltip).toHaveClass('h-8', 'w-8', 'rounded-control')

    const customTooltip = screen.getByRole('button', { name: 'Configure' })
    expect(customTooltip).toHaveAttribute('title', 'Configure settings')
  })
})

describe('Chip', () => {
  it('renders a chip with status-coloured icon and ink-coloured text', () => {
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
    const passedChip = passedText.closest('span.rounded-control')
    expect(passedChip).toHaveClass('bg-muted', 'text-foreground')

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

  it('rejects more than 5 tabs at runtime', () => {
    const sixTabs = [
      { id: 'a', label: 'A' },
      { id: 'b', label: 'B' },
      { id: 'c', label: 'C' },
      { id: 'd', label: 'D' },
      { id: 'e', label: 'E' },
      { id: 'f', label: 'F' },
    ] as unknown as readonly [TabItem<string>]

    expect(() => render(<Tabs label="Too many" items={sixTabs} value="a" onChange={() => undefined} />)).toThrow('at most 5 tabs')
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
    expect(title).toHaveClass('font-serif', 'text-title', 'font-semibold')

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

describe('FullAccessConfirmDialog', () => {
  function DialogHarness() {
    const [open, setOpen] = useState(false)

    return (
      <div>
        <button type="button" onClick={() => setOpen(true)}>
          Open dialog
        </button>
        <FullAccessConfirmDialog
          open={open}
          projectName="Demo"
          onCancel={() => setOpen(false)}
          onConfirm={() => setOpen(false)}
        />
      </div>
    )
  }

  it('traps Tab navigation inside the dialog and restores trigger focus on close (F-23)', () => {
    render(<DialogHarness />)

    const opener = screen.getByRole('button', { name: 'Open dialog' })
    opener.focus()
    fireEvent.click(opener)

    const cancel = screen.getByRole('button', { name: 'Cancel' })
    const confirm = screen.getByRole('button', { name: 'Enable Full access' })
    expect(document.activeElement).toBe(confirm)

    // Focus containment: Tab on Confirm wraps to Cancel, Shift+Tab on Cancel wraps to Confirm.
    fireEvent.keyDown(document, { key: 'Tab' })
    expect(document.activeElement).toBe(cancel)

    fireEvent.keyDown(document, { key: 'Tab', shiftKey: true })
    expect(document.activeElement).toBe(confirm)

    // If focus is outside the dialog, Tab pulls it back inside.
    opener.focus()
    fireEvent.keyDown(document, { key: 'Tab' })
    expect(document.activeElement).toBe(cancel)

    // Escape closes the dialog and restores focus to the trigger button.
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(document.activeElement).toBe(opener)
  })

  it('does not steal focus when parent re-renders with new inline callbacks while Confirm is focused (F-23)', () => {
    const { rerender } = render(
      <FullAccessConfirmDialog open={true} projectName="Demo" onCancel={() => undefined} onConfirm={() => undefined} />,
    )

    const confirm = screen.getByRole('button', { name: 'Enable Full access' })
    confirm.focus()
    expect(document.activeElement).toBe(confirm)

    rerender(<FullAccessConfirmDialog open={true} projectName="Demo" onCancel={() => undefined} onConfirm={() => undefined} />)
    expect(document.activeElement).toBe(confirm)
  })

  it('keeps focus inside dialog when buttons are disabled during busy state (F-23)', () => {
    const onCancel = vi.fn()
    render(<FullAccessConfirmDialog open={true} busy={true} onCancel={onCancel} onConfirm={() => undefined} />)

    const dialog = screen.getByRole('alertdialog')
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(onCancel).not.toHaveBeenCalled()

    fireEvent.keyDown(document, { key: 'Tab' })
    expect(document.activeElement).toBe(dialog)
  })

  it('lists git merge and distinguishes direct CLI rules from host-approved modes (R2-45)', () => {
    render(<FullAccessConfirmDialog open={true} projectName="Demo" onCancel={() => undefined} onConfirm={() => undefined} />)

    const dialog = screen.getByRole('alertdialog')
    expect(dialog).toHaveTextContent(/git commit/)
    expect(dialog).toHaveTextContent(/git push/)
    expect(dialog).toHaveTextContent(/git merge/)
    expect(dialog).toHaveTextContent(/git reset --hard/)
    expect(dialog).toHaveTextContent(/also to a step that is running now/)
    expect(dialog).toHaveTextContent(/is run outside it/)
  })
})

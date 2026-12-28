import { fireEvent, render, screen } from '@testing-library/react'
import { useState } from 'react'
import { describe, expect, it } from 'vitest'
import { createInitialRule } from './automationApi'
import { HookScope } from './HookScope'

function Demo() {
  const [rule, setRule] = useState(createInitialRule('hook'))
  return <><HookScope rule={rule} change={(patch) => setRule({ ...rule, ...patch })} />
    <output>{rule.step} / {rule.steps?.join(',')} / {rule.provider}</output></>
}

describe('Hook scope', () => {
  it('writes both representations for all providers and restores the wildcard', () => {
    render(<Demo />)
    for (const name of ['Plan', 'Implement']) {
      fireEvent.click(screen.getByRole('button', { name }))
    }
    expect(screen.getByRole('status')).toHaveTextContent('plan,implement / plan,implement / *')
    fireEvent.click(screen.getByRole('button', { name: 'All' }))
    expect(screen.getByRole('status')).toHaveTextContent('* / * / *')
  })
})

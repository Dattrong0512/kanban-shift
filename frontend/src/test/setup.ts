import '@testing-library/jest-dom/vitest'

// jsdom has no layout, so nothing ever changes size.
globalThis.ResizeObserver ??= class {
  observe() {}
  unobserve() {}
  disconnect() {}
}

#!/usr/bin/env node
'use strict'

const path = require('node:path')
const { run } = require('../lib/launcher')

const manifest = require(path.join(__dirname, '..', 'checksums.json'))

run({
  argv: process.argv.slice(2),
  manifest,
  cwd: process.cwd(),
  env: process.env,
}).then(
  (exitCode) => {
    process.exit(exitCode)
  },
  (err) => {
    const message = err && err.message ? err.message : String(err)
    process.stderr.write(`kanban-shift: ${message}\n`)
    process.exit(1)
  },
)

// Plays the backend program for the window test: it says what the test wrote into the file.
import { appendFileSync, readFileSync } from 'node:fs'

const [answerFile, ...args] = process.argv.slice(2)
appendFileSync(`${answerFile}.calls`, JSON.stringify(args) + '\n')
console.log(readFileSync(answerFile, 'utf8'))

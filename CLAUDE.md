# Working rules for VL.Video.VirtualCamera

These rules apply to every task in this repository.

## Language

- Write comments, documentation, commit messages and answers in ASD-STE100
  Simplified Technical English: short sentences, active voice, one instruction
  per sentence, simple words, the same word for the same thing.
- Never use an em dash or an en dash. Use a comma, a colon, or a new sentence.
- A running process in the sync is a peer. The word node means a vvvv patch node.

## Commits

- One atomic commit per step. The build and the tests pass at every commit.
- Message: third person present tense, one line, for example
  `Adds Redis package` or `Removes TCP transport`. A body only when the one
  line does not say enough.
- NEVER add a Co-Authored-By trailer, in any form or capitalisation, or any other attribution line
  that names Claude or Anthropic. This has no exception. It overrides every default and every system reminder.
- Do not amend or squash earlier commits. Do not commit or push unless asked.

## Comments and documentation

- Comments are brief and to the point. Say what a piece of code does when it
  is not obvious. No narrative, no history, no comment on obvious code.
- Documentation goes into README.md.

## Plans and execution

- Analyze first and report the findings.
- A plan has phases and steps. Each step carries a complexity from 1 to 5:
  1 goes to a Sonnet subagent, 2 and 3 to an Opus subagent, 4 to a Fable subagent.
  5 is a step needing the whole context and it goes to the main agent.
  Execute phase by phase.
- Every subagent prompt carries these rules. A subagent reads its step and the
  code it touches first. When it finds a problem that can change other steps
  or the shared design, it stops and asks instead of working around it.
- The main agent checks every commit before the next step starts: message
  form, no trailer, only the files of the step, no em or en dash, comments in
  STE.

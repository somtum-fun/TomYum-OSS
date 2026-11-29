# Contributing to somtum.fun

Thanks for helping! This applies to every somtum.fun repository unless the repository says otherwise.

## The basics

- **Open an issue first for anything big**, so we can agree on the approach before you spend the time.
- **Keep pull requests small and focused.** One change per pull request. A big feature lands as a series of small,
  reviewable steps, not one giant diff.
- **Test what you change**, and say how you tested it in the pull request.
- **Explain why**, not only what: what was wrong, what you changed, what you checked.
- For repositories that follow an upstream (TumThai follows [osu!](https://github.com/ppy/osu), for example), check the
  upstream's own rules before taking anything there. osu! currently doesn't let outside contributors open issues or pull
  requests (only [Discussions](https://github.com/ppy/osu/discussions)), and closes anything made, written or aided by
  AI. Don't send them somtum.fun's problems, or anything an AI helped with.

## AI and LLM tools

AI tools are fine to use. **Low-effort, unchecked output is not.** You are the author of everything you submit, and
**you are responsible for it**, whoever or whatever typed it.

### 1. Code: allowed, with a human in charge

You may use AI or LLM tools to help write code, as long as **you** do the work that matters:

- **You read and understand every line** before you submit it, and you can explain any of it when asked. "The AI wrote
  it" is not an answer in a review.
- **You test it properly:** run it, cover the change with tests where the repository has them, and report what you tested
  and how.
- **You keep it reviewable.** No huge generated changes, no "while I was there" rewrites, no thousands of lines of
  boilerplate or generated tests nobody asked for. Big work goes on its own branch, in small steps.
- **Mind the timing.** Large changes don't go in right before a release. A fix is only a fix if it doesn't add new bugs.

A pull request that looks generated and unchecked (it doesn't build, it invents APIs, it doesn't match the codebase, or
the author can't explain it) will be closed without a detailed review.

### 2. Issues and pull requests: written and opened by a person

**Bots and AI agents may not open issues or pull requests on their own.** No automated bug reports, no agent that scans
the code and files issues, no "AI-found" pull requests sent without a person checking them.

A bug report should come from someone who actually hit the bug, with real steps, logs or screenshots. Reports that are
clearly generated (vague, invented details, no way to reproduce) will be closed.

### 3. Writing: fine for help, not as a replacement

Using AI to **fix your English**, or to **draft** something you then check and rewrite in your own words, is fine,
especially if English isn't your first language. Please do!

Long, padded, generic text that says little (in issues, pull request descriptions, comments or docs) will be closed or
asked to be rewritten. Short and specific beats long and polished.

### 4. You are responsible

Using a tool doesn't move the responsibility to the tool. When you submit something, you answer for it:

- **Bugs and breakage.** If your change breaks something, it's yours to help fix, AI-written or not. Stay around for
  review and follow-ups; don't drop a pull request and disappear.
- **Licences and copyright.** AI tools can reproduce code from elsewhere. Only submit code you have the right to submit
  under this repository's licence. If you're not sure where something came from, don't submit it.
- **Secrets and private data.** Never paste tokens, passwords, keys, private server details or other people's data into
  an AI tool, and never commit them.
- **Security.** Don't submit code you don't understand that touches logins, accounts, scores, anti-cheat, payments or
  anything players trust us with. Ask first.
- **Honesty.** Don't present untested work as tested, or someone else's work as your own.

### In short

| | Allowed | Not allowed |
|---|---|---|
| Code | AI-assisted, read, understood and tested by you | Unreviewed, untested, giant or generated-for-its-own-sake |
| Issues and pull requests | Opened by a person who checked them | Opened by a bot or agent on its own |
| Text | Grammar fixes, drafts you rewrite | Padded, generic text nobody edited |
| Responsibility | You answer for every line, its bugs and its licence | "The AI did it" |

Maintainers may close anything that doesn't follow this, and may stop accepting contributions from anyone who keeps
sending it.

## Licence

By contributing, you agree that your work is released under the repository's licence.

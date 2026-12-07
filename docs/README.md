# DailyDocket documentation

How DailyDocket works today, for someone reading the code or setting up another computer. Start
with the overview; each page links to the next.

| Page | What it covers |
| --- | --- |
| [overview.md](overview.md) | What the app does, the four tabs, what works offline, and what needs Claude |
| [architecture.md](architecture.md) | The projects, how a sync and a send run, the hooks, the local tool server, and the safety rules |
| [computers.md](computers.md) | The computers DailyDocket runs on, what each one does, and how they share the nightly jobs |
| [data-and-sync.md](data-and-sync.md) | Where everything is stored, the data repository, and how computers stay in step |
| [design.md](design.md) | The full design: every decision, what was checked live, and why. The record of how it got here |
| [docket.example.yaml](docket.example.yaml) | The format of the personal configuration, `config/docket.yaml` in the data repository |

These pages describe the app as built (version 26.5.0, December 2026). When something changes, the
design records the decision and these pages are updated to match.

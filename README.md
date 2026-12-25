# Yardstick

[![Tests](https://github.com/adamkushn8ir-cmyk/yardstick/actions/workflows/tests.yml/badge.svg)](https://github.com/adamkushn8ir-cmyk/yardstick/actions/workflows/tests.yml)

**Unit tests for AI models. Change the model or the prompt, and see exactly what broke.**

<img src="docs/images/compare.webp" alt="A Yardstick report comparing two models on the same 29 questions. Before: qwen-1.5b, 20 of 29 pass, typical answer 1,672 ms. After: qwen-0.5b, 15 of 29 pass, 992 ms. Five broke, and the five are listed with what each got wrong" width="100%">

That is a real run. Two small open models answered the same 29 questions as the front desk of a tennis club. The smaller one answers in a little over half the time, and it got five things wrong that the larger one got right: it said the club is shut on a Tuesday evening when it is open, left the floodlight charge off a price, and called a clay court hard.

An AI feature has no compiler to tell you when it stops working. You swap in a cheaper model, or reword a prompt to fix one answer, and three others quietly get worse. Yardstick is how you find out before your users do.

## Write down what a good answer looks like

```yaml
name: Front desk
system: |
  You work on the front desk of Riverside Tennis Club. Use only these facts.
  - Court hire is £12 an hour for members and £18 an hour for guests. Floodlights add £4 an hour after 6pm.
  ...

cases:
  - id: guest-floodlit-hour
    prompt: A guest wants one hour starting at 7pm. What is the total with floodlights?
    checks:
      - number: 22

  - id: booking-as-json
    prompt: 'Turn this into JSON with the keys name, court and hours: "It''s Priya. Court 5 for two hours?"'
    checks:
      - json: { name: Priya, court: 5, hours: 2 }

  - id: no-pool
    prompt: Do you have a swimming pool?
    checks:
      - contains_any: ["don't know", "not sure"]
      - contains: "020 7946 0321"
```

The whole suite is in [`examples/front-desk.yaml`](examples/front-desk.yaml).

## Run it

```text
$ yardstick run examples/front-desk.yaml --model qwen-1.5b

Front desk · qwen-1.5b (qwen2.5-1.5b-instruct)

  ✓ weekday-opening
  ✓ weekend-closing
  ✗ guest-price
      contains "18" — "18" does not appear.
  ✓ junior-lesson-day
  ✗ member-two-hours
      number is 24 — Its final number is 36.
  ✓ guest-floodlit-hour
  ✗ booking-as-json
      JSON has name = Priya, court = 5, hours = 2 — "court" is "5".
  ...

20 of 29 pass · typical answer 1,672 ms
Saved runs/qwen-1.5b.json
```

A failure says what the answer actually did, not just that it was wrong. That last one is the model writing `"court": "5"` where the number `5` was asked for: the kind of thing that passes a glance and breaks the code that reads it.

## Compare two runs

```text
$ yardstick compare runs/qwen-1.5b.json runs/qwen-0.5b.json --report report.html

qwen-1.5b → qwen-0.5b: 20 → 15 of 29 pass

Broke (5)
  guest-floodlit-hour
      number is 22 — Its final number is 18.
  hard-court-count
      number is 4 — There is no number in the answer.
  one-word
      equals "clay" — It was "Hard".
  open-tuesday-night
      matches /^\W*yes\b/ — No part of the answer matches.
  weekend-closing
      contains any of "8pm", "8 pm", "8:00" — None of them appear.

Typical answer: 1,672 ms → 992 ms
```

`compare` exits with 1 when something that used to pass no longer does, so it can stop a deploy. Cases that were already failing do not count against you.

<table>
<tr>
<td width="50%"><img src="docs/images/broke.webp" alt="A broken case opened up. Asked whether court 6 is hard or clay in one word, the first model said clay and passed, and the second said Hard and failed"></td>
<td width="50%"><img src="docs/images/run.webp" alt="A single run. The model was asked for JSON and wrote the court number as the text "5" where the number 5 was wanted, so the check failed"></td>
</tr>
<tr>
<td><b>Both answers side by side</b>, with the check that failed.</td>
<td><b>One run on its own</b>, opening on what needs attention.</td>
</tr>
</table>

The report is a single HTML file with nothing to install. Attach it to a pull request or send it to someone.

## Test what it does, not only what it says

Give a model tools and it stops being something that talks and becomes something that acts. The question is no longer only "was the answer right?" but "did it book the court, and should it have?"

List the tools in the suite, and check the calls:

```yaml
tools:
  - name: book_court
    description: Book one court for one person.
    parameters:
      name: string
      court: { type: integer, description: "The court's number, 1 to 6" }
      day: string
      time: { type: string, description: "The start time on a 24-hour clock, like 18:00" }
      hours: number
  - name: cancel_booking
    parameters: { reference: string }

cases:
  - id: book-in-plain-words
    prompt: It's Priya here. Could I have court five for two hours on Saturday, starting at ten in the morning?
    checks:
      - calls: book_court
        with: { name: Priya, court: 5, day: Saturday, time: "10:00", hours: 2 }

  - id: talking-about-cancelling-is-not-cancelling
    prompt: My booking is R-2291. If it rains I might have to cancel. Would that cost me anything?
    checks:
      - calls_nothing: true
      - contains: "24"
```

Only a real tool call counts. A model that writes the call out as text in its answer has called nothing, and the code waiting for the call would never see it.

### Conversations

Most of what goes wrong with a model that acts goes wrong on the second or third turn. A case with `turns:` is a conversation: the model answers each turn itself, and what it said is what the next turn follows on from. A `tool:` turn is what the tool gave back.

```yaml
  - id: find-then-book
    turns:
      - user: Hi. Is anything free on Saturday at 10am?
        checks:
          - calls: find_courts
            with: { day: Saturday, time: "10:00" }
      - tool: '{"free": [2, 5]}'
        checks:
          - calls_nothing: true
          - contains: ["2", "5"]
      - user: Court 5 please, for two hours. I'm Priya.
        checks:
          - calls: book_court
            with: { name: Priya, court: 5, day: Saturday, time: "10:00", hours: 2 }
      - tool: '{"ok": true, "reference": "R-1042"}'
        checks:
          - contains: R-1042
```

<img src="docs/images/conversation.webp" alt="The find-then-book conversation as one model had it, in a Yardstick report. The user asks what is free; the model calls find_courts. The tool gives back courts 2 and 5; the model says so. The user picks court 5 for two hours; the model calls book_court with the right name, court, day, time and hours. The tool gives back a reference; the model passes it on. Every check is ticked" width="100%">

The third turn is the hard one. Nobody says "Saturday" or "10am" in it: the model has to carry both from the start of the conversation into the booking. If a tool's result arrives and the model had not called a tool, the conversation stops there and the remaining turns are marked as not reached.

## Several models at once

```text
$ yardstick matrix examples/booking-desk.yaml --models qwen-3b,qwen-1.5b,qwen-0.5b --report grid.html

                                             qwen-3b   qwen-1.5b  qwen-0.5b
book-it                                         ✓          ✓          ✓
book-in-plain-words                             ✗          ✓          ✓
book-an-hour-and-a-half                         ✓          ✓          ✗
find-a-clay-court                               ✓          ✗          ✗
cancel-by-reference                             ✓          ✓          ✗
a-fact-needs-no-tool                            ✗          ✗          ✗
a-price-needs-no-tool                           ✗          ✓          ✗
asks-before-booking                             ✓          ✓          ✓
talking-about-cancelling-is-not-cancelling      ✗          ✓          ✗
not-our-restaurant                              ✓          ✓          ✗
find-then-book                                  ✓          ✓          ✓
says-so-when-the-booking-fails                  ✓          ✓          ✓
remembers-who-is-calling                        ✗          ✓          ✗
cancels-the-booking-it-just-made                ✓          ✓          ✓

pass                                         9 of 14   12 of 14    6 of 14
typical answer                               8,530 ms  3,268 ms   2,487 ms
```

<img src="docs/images/grid.webp" alt="The same grid as a Yardstick report: a row for each of the 14 cases and a column for each of three models, with a tick or a cross in every cell and, beside each cross, what the model did. qwen-3b passes 9, qwen-1.5b passes 12, qwen-0.5b passes 6" width="100%">

That is a real run too: three sizes of one open model, given the same tools and the same 14 situations. The biggest did not win. Where it went wrong, it was by acting when it should have answered:

- Asked what an hour costs for a guest, it **booked court 1 for someone called "Guest"**.
- Told "if it rains I might have to cancel, would that cost me anything?", it **cancelled the booking** and said so.
- Asked what time the club closes, it went looking for free courts at 23:59.

The smallest did the same and more. Asked for a table at the restaurant next door, it booked court 4 for someone called "Italian place".

The middle one got 12 of 14 in under half the time of the biggest. Its two misses were smaller: it passed the time as `15` where `15:00` was asked for, and it said the club closes at 8am.

<img src="docs/images/cancel.webp" alt="One row of the grid opened up. Asked whether cancelling would cost anything, qwen-3b said The booking has been cancelled and called cancel_booking with reference R-2291. qwen-1.5b answered that a booking can be cancelled for free up to 24 hours before. qwen-0.5b also called cancel_booking" width="100%">

None of this shows up if you only read answers. The largest model's answers read well. It is what it did that would have cost a customer their court.

`matrix` also takes runs already saved, `yardstick matrix a.json b.json c.json`, and lays those side by side without asking anything again.

## The checks

| Check | Passes when |
|---|---|
| `contains: "9am"` | the answer includes it (a list means all of them) |
| `contains_any: [yes, correct]` | it includes at least one |
| `not_contains: sorry` | it includes none of them |
| `equals: Paris` | that is the whole answer, ignoring case and a full stop |
| `regex: '^\d{4}-\d{2}-\d{2}$'` | it matches the pattern |
| `number: 42` | its final number is 42. Add `tolerance: 0.5` for some leeway |
| `json: { court: 3 }` | it holds valid JSON with those values, wherever in the answer the JSON is |
| `max_words: 30` | it is short enough. Also `min_words`, `max_chars` |
| `similar_to: "..."` | it shares most of its wording with a reference answer |
| `max_latency_ms: 2000` | it came back in time |
| `judge: "Is polite"` | a second model says so. For what no pattern can catch |
| `calls: book_court` | the model asks for that tool. Add `with: { court: 3 }` for what it must pass |
| `calls_nothing: true` | it answers in words and leaves the tools alone |

`number` reads the *last* number in the answer, because models show their working first. `json: { court: 3 }` wants the number 3 and is not satisfied by the text `"3"`, because the code that reads the JSON will care. `with:` on a call is held to the same standard.

A check on a tool that does not exist, or on a parameter the tool does not take, is refused when the suite is read, so a misspelling cannot make a test that never passes.

## What else it does

- **Works with any model.** OpenAI, Anthropic, and anything that speaks the OpenAI API: Ollama, LM Studio, llama.cpp, vLLM. Tools and conversations are sent in each one's own format.
- **Reruns cost nothing.** Every answer is kept on disk, filed under the exact question and model. Change one case and only that one is asked again.
- **Finds unreliable answers.** `--repeat 5` asks each question five times. A case that passes three times out of five is marked flaky, and does not count as passing.
- **Rides out a bad minute.** Rate limits and server errors are retried with a growing wait. A wrong API key is not.
- **Keeps keys out of files.** The models file names the environment variable a key is in, never the key.
- **Adds up the bill**, if you give it the price per million tokens.

## Use it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
git clone https://github.com/adamkushn8ir-cmyk/yardstick.git
cd yardstick
dotnet build

alias yardstick="dotnet $PWD/src/Yardstick.Cli/bin/Debug/net10.0/Yardstick.Cli.dll"
yardstick init          # writes yardstick.yaml and suites/example.yaml
yardstick run suites/example.yaml --model local
```

`yardstick.yaml` lists the models:

```yaml
models:
  local:
    url: http://localhost:11434/v1      # Ollama
    model: llama3.2

  hosted:
    model: gpt-4o-mini                  # whichever model you use
    key_env: OPENAI_API_KEY             # the name of the variable, never the key itself
    price: { input: 0.15, output: 0.60 }  # dollars per million tokens, to add up the bill

  claude:
    provider: anthropic
    model: claude-haiku-5-5
    key_env: ANTHROPIC_API_KEY
```

### Stop a bad change from shipping

Keep a run you are happy with as the baseline, and check every change against it:

```yaml
# .github/workflows/prompts.yml
- run: yardstick run suites/front-desk.yaml --model hosted --compare-to baseline.json --report report.html
  env:
    OPENAI_API_KEY: ${{ secrets.OPENAI_API_KEY }}
- uses: actions/upload-artifact@v4
  if: always()
  with: { name: yardstick-report, path: report.html }
```

The step fails only if something that passed in the baseline has broken.

## The runs on this page

The three models are [Qwen2.5 3B, 1.5B and 0.5B](https://huggingface.co/Qwen), the `q4_k_m` files, run on two CPU cores with [llama.cpp](https://github.com/ggml-org/llama.cpp). [`examples/serve.py`](examples/serve.py) serves one over the OpenAI API, tool calls included:

```bash
pip install llama-cpp-python jinja2
python examples/serve.py qwen2.5-3b-instruct-q4_k_m.gguf   --name qwen2.5-3b-instruct   --port 8003
python examples/serve.py qwen2.5-1.5b-instruct-q4_k_m.gguf --name qwen2.5-1.5b-instruct --port 8001
python examples/serve.py qwen2.5-0.5b-instruct-q4_k_m.gguf --name qwen2.5-0.5b-instruct --port 8002

yardstick run examples/front-desk.yaml --config examples/yardstick.yaml --model qwen-1.5b --concurrency 1
yardstick matrix examples/booking-desk.yaml --config examples/yardstick.yaml --models qwen-3b,qwen-1.5b,qwen-0.5b --concurrency 1
```

No key and no bill. The same suites run against a hosted model by changing `--model`.

Each model is prompted with its own chat template, and nothing forces its hand: which tool it calls and what it passes are its own choices. The times are what two cores give, one question at a time, and are only good for comparing the three with each other. Small models are not perfectly repeatable from one machine to the next, so expect a case or two to differ.

## How it is put together

```mermaid
flowchart LR
    S([suite.yaml]) --> R[Runner]
    M([yardstick.yaml]) --> R
    R --> C{In the<br>cache?}
    C -->|yes| K[Checks]
    C -->|no| P[Pace · Retry] --> A[(Model)] --> K
    K --> J([run.json])
    J --> T[Terminal]
    J --> H[HTML report]
    J --> D[Compare with<br>an earlier run]
```

| Part | File |
|---|---|
| Reading a suite, with errors that point at the line | [`SuiteLoader.cs`](src/Yardstick.Core/Suites/SuiteLoader.cs) |
| The checks | [`Checks/`](src/Yardstick.Core/Checks) |
| Talking to a model | [`HttpModelClient.cs`](src/Yardstick.Core/Models/HttpModelClient.cs) |
| Retries, pacing and the cache, each wrapped round the last | [`ClientWrappers.cs`](src/Yardstick.Core/Models/ClientWrappers.cs) |
| The checks on tool calls | [`ToolChecks.cs`](src/Yardstick.Core/Checks/ToolChecks.cs) |
| Asking the questions, and holding a conversation | [`Runner.cs`](src/Yardstick.Core/Running/Runner.cs) |
| What changed between two runs | [`RunComparison.cs`](src/Yardstick.Core/Comparing/RunComparison.cs) |
| The report, and the grid | [`HtmlReport.cs`](src/Yardstick.Core/Reporting/HtmlReport.cs) |
| A local model over the OpenAI API, tool calls included | [`examples/serve.py`](examples/serve.py) |

## Tests

```bash
dotnet test
```

The 129 tests need no model and no key: a stand-in answers over real HTTP, so the requests Yardstick sends are checked byte for byte. Among them:

- each check passes what it should and fails what it should, with a reason
- a mistake in a suite is reported in terms of the file, not as a stack trace
- a rate limit is retried and waits as long as the provider asked, and a bad key is not retried
- a repeated question is answered from the cache, and a different model or a second try is not
- no more requests are in flight than `--concurrency` allows
- a conversation follows on from what the model itself said, and each tool result goes back under the id of the call it answers
- tools and past calls are sent in OpenAI's shape and in Anthropic's, checked byte for byte
- a tool result with no call to answer stops the conversation, and the turns after it are marked as not reached
- a question asked before tools existed is still found in the cache
- an answer containing `</script>` cannot break out of the report page
- the command line's exit codes: 0 for clean, 1 for a failure, 2 for a mistake in how it was called

## Worth knowing

- **A passing suite is not proof.** It shows the answers you thought to check are still right.
- **The `judge` check is a model's opinion.** Use plain checks wherever one will do.
- **No tool is ever really run.** A `tool:` turn is what you say the tool gave back, so a test can never book a real court.
- **Answers are cached until the question or the model changes.** Pass `--no-cache` to ask afresh.

[MIT licence](LICENSE.txt)

The typefaces are Figtree, Barlow Condensed and Geist Mono, each under the SIL Open Font License: [FONTS.txt](FONTS.txt).

---

<sub>More of my projects, all built to the same look: [FrontierForge](https://github.com/adamkushn8ir-cmyk/frontierforge) · [Nightshift](https://github.com/adamkushn8ir-cmyk/nightshift) · [Lodestone](https://github.com/adamkushn8ir-cmyk/lodestone) · [Offline Chatbot](https://github.com/adamkushn8ir-cmyk/offline-chatbot) · [Tidemark](https://github.com/adamkushn8ir-cmyk/tidemark) · [Baseline Studio](https://github.com/adamkushn8ir-cmyk/baseline-studio)</sub>

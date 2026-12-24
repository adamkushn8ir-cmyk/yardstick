# Yardstick

[![Tests](https://github.com/adamkushn8ir-cmyk/yardstick/actions/workflows/tests.yml/badge.svg)](https://github.com/adamkushn8ir-cmyk/yardstick/actions/workflows/tests.yml)

**Unit tests for AI models. Change the model or the prompt, and see exactly what broke.**

<img src="docs/images/compare.webp" alt="A Yardstick report comparing two models on the same 29 questions. Before: qwen-1.5b, 19 of 29 pass, typical answer 1,935 ms. After: qwen-0.5b, 15 of 29 pass, 911 ms. Five broke and one was fixed, and the five are listed with what each got wrong" width="100%">

That is a real run. Two small open models answered the same 29 questions as the front desk of a tennis club. The smaller one is twice as fast, and it got five things wrong that the larger one got right: it said the club is shut on a Tuesday evening when it is open, left the floodlight charge off a price, and called a clay court hard.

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

19 of 29 pass · typical answer 1,935 ms
Saved runs/qwen-1.5b.json
```

A failure says what the answer actually did, not just that it was wrong. That last one is the model writing `"court": "5"` where the number `5` was asked for: the kind of thing that passes a glance and breaks the code that reads it.

## Compare two runs

```text
$ yardstick compare runs/qwen-1.5b.json runs/qwen-0.5b.json --report report.html

qwen-1.5b → qwen-0.5b: 19 → 15 of 29 pass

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

Fixed (1)
  cancel-too-late

Typical answer: 1,935 ms → 911 ms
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

`number` reads the *last* number in the answer, because models show their working first. `json: { court: 3 }` wants the number 3 and is not satisfied by the text `"3"`, because the code that reads the JSON will care.

## What else it does

- **Works with any model.** OpenAI, Anthropic, and anything that speaks the OpenAI API: Ollama, LM Studio, llama.cpp, vLLM.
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

## The run on this page

The two models are [Qwen2.5 1.5B and 0.5B](https://huggingface.co/Qwen), run on a laptop-sized machine with [llama.cpp](https://github.com/ggml-org/llama.cpp), which speaks the OpenAI API:

```bash
pip install "llama-cpp-python[server]"
python -m llama_cpp.server --model qwen2.5-1.5b-instruct-q4_k_m.gguf --model_alias qwen2.5-1.5b-instruct --port 8001
python -m llama_cpp.server --model qwen2.5-0.5b-instruct-q4_k_m.gguf --model_alias qwen2.5-0.5b-instruct --port 8002

yardstick run examples/front-desk.yaml --config examples/yardstick.yaml --model qwen-1.5b
```

No key and no bill. The same suite runs against a hosted model by changing `--model`.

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
| Asking the questions | [`Runner.cs`](src/Yardstick.Core/Running/Runner.cs) |
| What changed between two runs | [`RunComparison.cs`](src/Yardstick.Core/Comparing/RunComparison.cs) |
| The report | [`HtmlReport.cs`](src/Yardstick.Core/Reporting/HtmlReport.cs) |

## Tests

```bash
dotnet test
```

The 103 tests need no model and no key: a stand-in answers over real HTTP, so the requests Yardstick sends are checked byte for byte. Among them:

- each check passes what it should and fails what it should, with a reason
- a mistake in a suite is reported in terms of the file, not as a stack trace
- a rate limit is retried and waits as long as the provider asked, and a bad key is not retried
- a repeated question is answered from the cache, and a different model or a second try is not
- no more requests are in flight than `--concurrency` allows
- an answer containing `</script>` cannot break out of the report page
- the command line's exit codes: 0 for clean, 1 for a failure, 2 for a mistake in how it was called

## Worth knowing

- **A passing suite is not proof.** It shows the answers you thought to check are still right.
- **The `judge` check is a model's opinion.** Use plain checks wherever one will do.
- **Answers are cached until the question or the model changes.** Pass `--no-cache` to ask afresh.

[MIT licence](LICENSE.txt)

The typefaces are Figtree, Barlow Condensed and Geist Mono, each under the SIL Open Font License: [FONTS.txt](FONTS.txt).

---

<sub>More of my projects, all built to the same look: [FrontierForge](https://github.com/adamkushn8ir-cmyk/frontierforge) · [Nightshift](https://github.com/adamkushn8ir-cmyk/nightshift) · [Lodestone](https://github.com/adamkushn8ir-cmyk/lodestone) · [Offline Chatbot](https://github.com/adamkushn8ir-cmyk/offline-chatbot) · [Tidemark](https://github.com/adamkushn8ir-cmyk/tidemark) · [Baseline Studio](https://github.com/adamkushn8ir-cmyk/baseline-studio)</sub>

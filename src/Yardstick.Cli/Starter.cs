namespace Yardstick.Cli;

internal static class Starter
{
    public const string Config = """
        # The models Yardstick can test. Anything that speaks the OpenAI API works:
        # OpenAI, Ollama, LM Studio, llama.cpp, vLLM. Keys are read from environment variables, never written here.
        models:
          local:
            url: http://localhost:11434/v1     # Ollama's address
            model: llama3.2

          # gpt:
          #   model: gpt-4o-mini
          #   key_env: OPENAI_API_KEY
          #   price: { input: 0.15, output: 0.60 }   # dollars per million tokens

          # claude:
          #   provider: anthropic
          #   model: claude-haiku-5-5
          #   key_env: ANTHROPIC_API_KEY
        """;

    public const string Suite = """
        name: Example
        system: Answer in one short sentence.
        defaults:
          temperature: 0
          max_tokens: 200

        cases:
          - id: capital
            prompt: What is the capital of France?
            checks:
              - contains: Paris
              - max_words: 20

          - id: sum
            prompt: What is 17 + 26?
            checks:
              - number: 43

          - id: booking-as-json
            prompt: 'Turn this into JSON with the keys name, court and time: "Sam wants court 3 at 6pm".'
            checks:
              - json: { name: Sam, court: 3 }
        """;
}

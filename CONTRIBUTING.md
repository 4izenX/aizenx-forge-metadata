# Contributing

Open an [issue](https://github.com/4izenX/aizenx-forge-metadata/issues) with the version, operating system, expected result and smallest synthetic example that reproduces the problem. Describe failures in text and redact machine-specific details.

## Before opening a pull request

1. Create a topic branch from `main`. Keep the change focused on one behavior.
2. Add a regression test using invented inputs and run the offline suite below.
3. Update the README when the public interface or supported formats change.
4. Review `git diff --cached` and `git diff --cached --check`. Submit only original source, documentation and tests that you can license under [MIT](LICENSE).

Run `dotnet run --project tests -c Release` with .NET 10. For codec changes, include a round trip and a malformed input case. Generate all sample bytes from source.

Keep dependencies external. Exclude game data, exports, third-party code, generated bindings, binaries, logs, captures, credentials and personal paths. Never attach private data to issues or pull requests.

Explain the change, how you tested it and what remains unverified. Maintainers can reproduce the checks without access to your machine.

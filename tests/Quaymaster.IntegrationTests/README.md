# Integration tests

`dotnet test tests/Quaymaster.IntegrationTests` runs the deterministic tests by default. Tests marked `Category=Live` are excluded unless the opt-in below is set.

## Live Docker tests (opt-in)

Run live tests only against an isolated, disposable Docker daemon and a dedicated local test registry/fixtures. Never point these tests at a workstation, shared, or production daemon: some tests create/remove labeled test containers and fixture stacks, and registry-dependent cases publish fixture images. Install/provision the required images and registry in that disposable environment before running; the tests must not pull missing prerequisites automatically.

Explicit opt-in:

```sh
QM_RUN_LIVE_DOCKER_TESTS=1 dotnet test tests/Quaymaster.IntegrationTests
```

The opt-in causes `Category=Live` tests to be included. Do not execute this command unless the Docker daemon and registry are confirmed disposable and isolated. The default run excludes live tests and must not contact Docker or the registry.

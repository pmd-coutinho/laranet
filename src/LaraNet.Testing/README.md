# LaraNet.Testing

Laravel-style feature tests for LaraNet apps. The package sends requests into the app in process, through the app's real kernel, routes and middleware, with no socket. It provides fluent assertions for responses, JSON, sessions, Blade views and Inertia pages. It also provides `ActingAs` (with `Sanctum.ActingAs`), `WithoutMiddleware`, time travel, the `Event`, `Queue`, `Bus`, `Mail` and `Notification` fakes, and a fresh PostgreSQL schema per test class.

The package does not need a particular test framework: a failed assertion throws `AssertionFailedException`, which xunit, NUnit, MSTest and TUnit all report as a failure.

See [Testing](../../docs/guide/testing.md) in the guide and the [parity table](../../docs/parity/testing.md).

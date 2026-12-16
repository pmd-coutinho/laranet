# Security policy

LaraNet is an experiment, not a production-ready framework. Its APIs change, and it has had no security audit. Do
not use it to run anything that needs to be secure.

## Reporting a vulnerability

Please report vulnerabilities privately, through GitHub's private vulnerability reporting: on the repository's
**Security** tab, select **Report a vulnerability**
([direct link](https://github.com/pmd-coutinho/laranet/security/advisories/new)). Do not open a public issue, pull
request or discussion for a vulnerability.

Include what you can of:

- the affected package and version, or the commit;
- what an attacker can do, and under which configuration;
- steps or a small program that reproduce it.

You should get an answer within a week. Fixes go to `main`; there are no maintained release branches.

## Supported versions

Only the latest commit on `main` is supported. The packages are not published to nuget.org yet.

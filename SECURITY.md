# Security

vmlab installs a service that runs as SYSTEM and runs untrusted code in VMs, so security reports matter.

**Please don't open a public issue for a security problem.** Report it privately through GitHub instead:
on this repository's **Security** tab, choose **Report a vulnerability**
([how it works](https://docs.github.com/code-security/security-advisories/guidance-on-reporting-and-writing-information-about-vulnerabilities/privately-reporting-a-security-vulnerability)).
Include what you did, what happened, and the vmlab version (`vmlab --version`).

Only the latest release gets security fixes.

What vmlab aims to guarantee is described under [Security and isolation boundaries](docs/setup.md#security-and-isolation-boundaries)
and in [docs/architecture.md](docs/architecture.md), including its limits (for example, company servers on public IP
addresses reached over a VPN).

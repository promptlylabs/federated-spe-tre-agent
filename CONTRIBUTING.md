# Contributing

This is Promptly Health's private repository for the SPMS Federated SPE.

## Code from elsewhere

Part of this repository comes from open-source projects (see `NOTICE`). When you add code you didn't write, from
5S-TES, DARE-Control or anywhere else:

1. Check its licence allows it, and keep the licence's terms.
2. Keep every copyright and licence header in the files you copy, unchanged.
3. Add the project to `NOTICE`: its name, address, copyright holder, licence, and the upstream commit you copied from.
   Put the licence text in `licenses/` if it isn't there yet.
4. If it comes with a `NOTICE` file of its own, keep its content: copy it next to the code (as `Egress/NOTICE` does) or
   into the root `NOTICE`.
5. Say in `docs/5s-tes-fork.md`, or in a README next to the code, what it is and what you changed.

Never remove or change another project's copyright, licence or `NOTICE` text. If in doubt, ask before merging.

## Changes

- One branch per Jira ticket, named after it (`ANZE-<n>-<short-description>`).
- Pull requests are titled `type(scope): summary`, with a summary, the key decisions and a test plan.
- Run the unit suites before asking for review; `dev/federated/README.md` describes the dev stack and the integration
  tests.

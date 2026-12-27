## ADDED Requirements

### Requirement: Explicit Stripe sandbox testing

The Commerce development stack SHALL use the simulator unless the operator explicitly selects Stripe sandbox testing.

#### Scenario: Ordinary development

- **WHEN** a developer starts Commerce without enabling Stripe
- **THEN** no Stripe CLI, external API or credentials are required

#### Scenario: Sandbox checkout

- **WHEN** Stripe is selected and the development sandbox is configured
- **THEN** Checkout uses sandbox prices and the listener forwards signed events to that run's Orders endpoint

#### Scenario: Invalid settings

- **WHEN** the developer requests Stripe without a test credential or with an invalid catalog
- **THEN** startup fails without printing credentials or falling back to simulated billing

### Requirement: Isolated CI

CI SHALL keep Stripe checks separate from the default tests and the development sandbox.

#### Scenario: Manual CI verification

- **WHEN** the sandbox check runs on main
- **THEN** it uses the CI credential and verifies the intended Stripe test account and listener authorization

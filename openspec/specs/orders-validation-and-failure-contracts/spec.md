# orders-validation-and-failure-contracts Specification

## Purpose

Keep Orders input validation and transport, delivery and broker failure outcomes consistent without changing public contracts or exposing configured values.

## Requirements

### Requirement: Reject invalid Orders input before business work

Orders SHALL reject deterministic invalid command, query and consumed-message input before the owning handler performs protected work. Transport binding and admission SHALL retain their existing precedence, and state-dependent outcomes SHALL retain their existing public semantics.

#### Scenario: An admitted HTTP request fails validation

- **WHEN** a caller admitted to an Orders v1 operation supplies invalid business input
- **THEN** Orders returns the existing safe `400 invalid_request` Problem Details with public field names, reasons and codes, without exposing input values
- **AND** if the operation distinguishes missing from explicit zero, binding and validation retain that distinction
- **AND** a transparent gateway forwards the complete response without rewriting it.

#### Scenario: An admitted private RPC supplies invalid application input

- **WHEN** a private RPC passes transport checks and fails application validation during dispatch
- **THEN** Orders returns gRPC `InvalidArgument` in the existing safe error format without invoking the business handler or changing protobuf contracts.

#### Scenario: Admission and state decisions precede unauthorized work

- **WHEN** credentials, tenant scope or operation binding are denied, including for a request with invalid business input
- **THEN** the existing boundary denies the request without dispatch or protected data access
- **AND** admitted use cases still distinguish not found, conflict and unsupported selection with the existing 404, 409 and 422 outcomes.

### Requirement: Classify transport and delivery failures without losing their meaning

Orders SHALL preserve transport-owned errors and service-owned Problem Details. Permanently malformed broker messages SHALL produce diagnostic dead letters without retrying the invalid business operation; recognized transient failures SHALL be retried only within the configured bound.

#### Scenario: A routed Orders operation fails before writing a response

- **WHEN** an Orders public operation encounters a known unavailable dependency
- **THEN** the existing sanitized 503 is returned, while an unexpected failure returns a safe 500 and emits a correlated private diagnostic
- **AND** caller cancellation, Kestrel's existing 413, and an already-started response are not rewritten as dependency failures.

#### Scenario: A non-business or empty authorization response completes

- **WHEN** an eligible Orders HTTP operation returns an empty 401 or 403
- **THEN** its existing auth Problem Details are supplied without losing challenge headers or replacing a body already written
- **AND** routing 404s, health, private RPC and internal webhook contracts are not rewritten by the public status-body policy.

#### Scenario: Permanent and transient broker failures are distinct

- **WHEN** Orders consumes a deserialized permanently malformed message or experiences a recognized transient dependency failure during consumption
- **THEN** the malformed message goes directly to the configured durable dead-letter path with a safe diagnostic and zero business-handler invocations
- **AND** the transient failure follows bounded retries with recovery or a terminal dead letter, never a false success
- **AND** a rejected delivery makes no partial domain write or success event.

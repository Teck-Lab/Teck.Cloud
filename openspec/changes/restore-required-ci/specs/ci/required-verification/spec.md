## ADDED Requirements

### Requirement: Preserve full-history scanning

CI SHALL scan full history and exclude only explicitly classified historical false positives.

#### Scenario: New secret removed in a later commit

- **WHEN** a new synthetic positive control is committed then deleted
- **THEN** the history scan still fails

### Requirement: Recover from Maven Central throttling

The identity image build SHALL retry a throttled Central dependency on a fixed mirror once and retain checksum enforcement.

#### Scenario: Central returns 429

- **WHEN** the primary download is throttled and the mirror supplies valid dependencies
- **THEN** the image can build and run the identity tests

#### Scenario: Integrity failure

- **WHEN** a checksum mismatches or the mirror also fails
- **THEN** the build fails

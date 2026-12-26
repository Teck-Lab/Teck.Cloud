# syntax=docker/dockerfile:1
# Disposable evaluation only: normal Aspire/KIND/Testcontainers image does not include KETE.
FROM dhi.io/keycloak:26.8.4-debian13@sha256:4e7d8d8faa03d2bde0b555e057f11b6e80f3d936bf7d8d05ce3f1dba45967e22
ADD --chown=65532:65532 --checksum=sha256:10a817cba3c6c67b35d1625fc5fd31ce6aade982e81fc175ba108f36cdef06ce https://github.com/FortuneN/kete/releases/download/2026.08.27.08.03/kete.jar /usr/share/keycloak/providers/kete.jar
RUN /opt/keycloak/bin/kc.sh build --db=postgres --health-enabled=true --metrics-enabled=true --features=opentelemetry \
    --http-relative-path=/ --http-management-relative-path=/
ENV kete.enabled=false
USER 65532:65532
ENTRYPOINT ["/opt/keycloak/bin/kc.sh"]
CMD ["start", "--optimized"]

# Quaymaster-Net Multi-Host Support - Implementation Plan

## Overview

Add support for monitoring multiple Docker hosts from a single Quaymaster instance.

## Architecture Changes

### 1. Configuration (`QmConfig.cs`, `QmConfigLoader.cs`)

- Add `QM_HOSTS` - comma-separated `name=endpoint` pairs (unix:///path, tcp://host:port, docker://host:port)
- Add `QM_DEFAULT_HOST` - default host when not specified
- Backward compatibility: if `QM_HOSTS` not set, use `QM_DOCKER_SOCKET` with name "local"

### 2. Database Migration (v4)

- Add `hosts` table (name, endpoint, labels, enabled, created_at)
- Add `host TEXT NOT NULL DEFAULT 'local'` to: events, stats_rollups, ignored_targets, operations, runs, notification_deliveries
- Recreate `stats_rollups` with composite PK (host, container_id, minute)
- Add indexes on host columns

### 3. Core Types

- `HostConfig` - name, endpoint, DockerEngineAdapter, guard, self-container info
- `HostServices` - all per-host services (containers, compose, events, stats, inventory, etc.)
- `QmContext` - holds `hosts: Map<string, HostConfig>` and `hostServices: Map<string, HostServices>`

### 4. Docker Engine

- `DockerEngineAdapter` takes endpoint in constructor (not from config)
- `DockerHttp` already supports unix://, tcp:// prefixes
- Add `docker://host:port` support

### 5. Dependency Injection

- Register per-host services in `DockerDependencyInjection.cs`
- Create `HostServiceProvider` for each host
- Shared services (auth, db, notifications, maintenance) remain global
- Per-host services (engine, containers, compose, events, stats, inventory, updates, cleanup) created per host

### 6. Background Workers

- EventWatcher and StatsSampler run per host
- Route events/samples with host context
- Housekeeping loops iterate hosts

### 7. API Endpoints

- All endpoints accept optional `host` query parameter (default = defaultHost)
- Add `/system/hosts` endpoint
- Response DTOs include `host` field

### 8. Shared Types (DTOs)

- Add `host` to: ContainerSummary, ComposeProjectSummary, ImageSummary, VolumeSummary, NetworkSummary, HostMetrics, DockerEventRecord
- Add `HostInfo` type

## Implementation Steps

1. Update QmConfig and QmConfigLoader
2. Create database migration
3. Update repositories with host parameter
4. Refactor DockerEngineAdapter for per-host
5. Create HostConfig/HostServices types
6. Update DI to build per-host service maps
7. Update background tasks for multi-host
8. Update API endpoints
9. Update DTOs
10. Update .env.example

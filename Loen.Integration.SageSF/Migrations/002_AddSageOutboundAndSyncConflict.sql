-- sage_outbound: planned Sage writes for review/approval (§6.2)
IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'sage_outbound')
CREATE TABLE sage_outbound (
    id              INT IDENTITY(1,1) PRIMARY KEY,
    entity          VARCHAR(50)     NOT NULL,
    sage_key        VARCHAR(100)    NOT NULL,
    sf_id           VARCHAR(18),
    changes         NVARCHAR(MAX),          -- JSON: field → {old, new}
    base_sage_hash  VARCHAR(64),
    status          VARCHAR(20)     NOT NULL DEFAULT 'pending',
        -- pending / validated / approved / applied / rejected / held_conflict
    boi_message     NVARCHAR(MAX),
    created_at      DATETIME2       NOT NULL DEFAULT GETUTCDATE(),
    modified_at     DATETIME2       NOT NULL DEFAULT GETUTCDATE(),
    created_by      VARCHAR(50),
    reviewed_by     VARCHAR(50),
    reviewed_at     DATETIME2
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_sage_outbound_entity_status')
CREATE INDEX IX_sage_outbound_entity_status ON sage_outbound (entity, status);
GO

-- sync_conflict: both sides changed the same field (§6.2, §8.2)
IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'sync_conflict')
CREATE TABLE sync_conflict (
    id              INT IDENTITY(1,1) PRIMARY KEY,
    entity          VARCHAR(50)     NOT NULL,
    sage_key        VARCHAR(100)    NOT NULL,
    sf_id           VARCHAR(18),
    field_name      VARCHAR(100)    NOT NULL,
    sage_value      NVARCHAR(500),
    sf_value        NVARCHAR(500),
    sage_modified   DATETIME2,
    sf_modified     DATETIME2,
    resolution      VARCHAR(20),            -- sage_wins / sf_wins / manual
    resolved_value  NVARCHAR(500),
    reviewed        BIT             NOT NULL DEFAULT 0,
    created_at      DATETIME2       NOT NULL DEFAULT GETUTCDATE()
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_sync_conflict_unreviewed')
CREATE INDEX IX_sync_conflict_unreviewed ON sync_conflict (reviewed, entity);
GO

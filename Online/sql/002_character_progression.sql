-- 停止联机服务后执行。保留角色、经验、培养额度和历史操作号。
USE mserver_online;

SET @add_character_level = IF(
    EXISTS (SELECT 1 FROM information_schema.columns
            WHERE table_schema = DATABASE() AND table_name = 'owned_character' AND column_name = 'character_level'),
    'DO 0',
    'ALTER TABLE owned_character ADD COLUMN character_level INT NULL'
);
PREPARE migration_stmt FROM @add_character_level;
EXECUTE migration_stmt;
DEALLOCATE PREPARE migration_stmt;

SET @add_receipt_level = IF(
    EXISTS (SELECT 1 FROM information_schema.columns
            WHERE table_schema = DATABASE() AND table_name = 'training_operation' AND column_name = 'character_level'),
    'DO 0',
    'ALTER TABLE training_operation ADD COLUMN character_level INT NULL'
);
PREPARE migration_stmt FROM @add_receipt_level;
EXECUTE migration_stmt;
DEALLOCATE PREPARE migration_stmt;

-- 回执使用当次操作后的经验换算，避免旧回执错误地返回当前角色等级。
UPDATE owned_character SET character_level = 1 + (experience DIV 100) WHERE character_level IS NULL;
UPDATE training_operation SET character_level = 1 + (experience DIV 100) WHERE character_level IS NULL;

ALTER TABLE owned_character MODIFY COLUMN character_level INT NOT NULL DEFAULT 1;
ALTER TABLE training_operation MODIFY COLUMN character_level INT NOT NULL;

INSERT INTO online_schema_version (version) VALUES (2)
ON DUPLICATE KEY UPDATE version = version;

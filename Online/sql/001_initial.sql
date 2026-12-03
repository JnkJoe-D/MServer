-- 由部署人员对独立的本机联调库执行。运行时账号只需要 DML 权限。
CREATE DATABASE IF NOT EXISTS mserver_online CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;
USE mserver_online;

CREATE TABLE IF NOT EXISTS online_schema_version (
    version INT NOT NULL PRIMARY KEY
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS online_account (
    account_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    username VARCHAR(24) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    salt BINARY(16) NOT NULL,
    password_hash BINARY(32) NOT NULL,
    UNIQUE KEY uq_account_username (username)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS online_player (
    player_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    account_id BIGINT NOT NULL,
    UNIQUE KEY uq_player_account (account_id),
    FOREIGN KEY (account_id) REFERENCES online_account (account_id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS player_realm (
    player_id BIGINT NOT NULL,
    realm_id VARCHAR(48) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    active_character_id BIGINT NULL,
    training_credits INT NOT NULL DEFAULT 1 CHECK (training_credits >= 0),
    PRIMARY KEY (player_id, realm_id),
    FOREIGN KEY (player_id) REFERENCES online_player (player_id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS owned_character (
    character_id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
    player_id BIGINT NOT NULL,
    realm_id VARCHAR(48) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    definition_id INT NOT NULL,
    experience INT NOT NULL DEFAULT 0 CHECK (experience >= 0),
    UNIQUE KEY uq_realm_definition (player_id, realm_id, definition_id),
    FOREIGN KEY (player_id, realm_id) REFERENCES player_realm (player_id, realm_id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS training_operation (
    player_id BIGINT NOT NULL,
    realm_id VARCHAR(48) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    operation_id CHAR(32) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    character_id BIGINT NOT NULL,
    definition_id INT NOT NULL,
    experience INT NOT NULL,
    training_credits INT NOT NULL,
    PRIMARY KEY (player_id, realm_id, operation_id),
    FOREIGN KEY (player_id, realm_id) REFERENCES player_realm (player_id, realm_id)
) ENGINE=InnoDB;

INSERT INTO online_schema_version (version) VALUES (1)
ON DUPLICATE KEY UPDATE version = version;

-- Rows retained by the first deployment after Start: definition version 1 awaits the
-- `prepared` reply to its export.prepare request. Literal values; never regenerate them.
INSERT INTO exports.processes
    ("WorkflowType", "Id", "TenantKey", "DefinitionVersion", "Version", "Status",
     "ContinuationName", "PendingCommandId", "InitialInput", "State", "Operations")
VALUES ('document-export', '84179010-ce2a-4085-87f5-806c71b14a65', NULL, 1, 1, 1,
    'prepared', '48c2ccef-823b-4fa7-8393-2b7e2acfe41c',
    '{"exportId":"0c56478a-6b86-45ce-ac42-3ce8fc988d72","format":"pdf"}',
    '{"exportId":"0c56478a-6b86-45ce-ac42-3ce8fc988d72","format":"pdf","phase":"preparing"}',
    '[{"commandId":"48c2ccef-823b-4fa7-8393-2b7e2acfe41c","requestName":"export.prepare","continuationName":"prepared","outcome":null}]');
INSERT INTO exports.outgoing
    (message_id, destination, message_name, schema_version, payload, correlation_id, attempts)
VALUES ('48c2ccef-823b-4fa7-8393-2b7e2acfe41c', 'export.prepare', 'export.prepare', 1,
    '{"exportId":"0c56478a-6b86-45ce-ac42-3ce8fc988d72","format":"pdf"}',
    '84179010-ce2a-4085-87f5-806c71b14a65', 0);

-- Rows retained by the first deployment after its `prepared` continuation: definition
-- version 1 awaits the `approve` input and its state has no later optional annotation.
-- Literal values; never regenerate them.
INSERT INTO exports.processes
    ("WorkflowType", "Id", "TenantKey", "DefinitionVersion", "Version", "Status",
     "ContinuationName", "PendingCommandId", "InitialInput", "State", "Operations")
VALUES ('document-export', '84179010-ce2a-4085-87f5-806c71b14a65', NULL, 1, 2, 3,
    'approve', NULL,
    '{"exportId":"0c56478a-6b86-45ce-ac42-3ce8fc988d72","format":"pdf"}',
    '{"exportId":"0c56478a-6b86-45ce-ac42-3ce8fc988d72","format":"pdf","phase":"awaiting-approval"}',
    '[{"commandId":"48c2ccef-823b-4fa7-8393-2b7e2acfe41c","requestName":"export.prepare","continuationName":"prepared","outcome":{"producerKey":"renderer","messageName":"export.prepared","schemaVersion":1,"payload":{"exportId":"0c56478a-6b86-45ce-ac42-3ce8fc988d72","succeeded":true}}}]');
INSERT INTO exports.outgoing
    (message_id, destination, message_name, schema_version, payload, correlation_id, attempts)
VALUES ('48c2ccef-823b-4fa7-8393-2b7e2acfe41c', 'export.prepare', 'export.prepare', 1,
    '{"exportId":"0c56478a-6b86-45ce-ac42-3ce8fc988d72","format":"pdf"}',
    '84179010-ce2a-4085-87f5-806c71b14a65', 0);

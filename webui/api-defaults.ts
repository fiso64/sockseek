import schema from '../docs/openapi.json' with { type: 'json' };

const schemas = schema.components.schemas;
export const nestedPageSize = schemas.TransferTimelineScopeDto.properties.folderCompletionLimit.default;
export const jobPageSize = schemas.JobListScopeDto.properties.limit.default;

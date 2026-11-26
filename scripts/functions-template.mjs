#!/usr/bin/env node
import { resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { inlinePathRefs } from './inline-path-refs.mjs';
import {
  checkTemplateAgainstOpenApi,
  writeTemplateFromOpenApi
} from '../src/ODataApi.FunctionApp/tools/template-tools.mjs';

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const specPath = resolve(repoRoot, 'openapi/odata-api.yaml');
const templateRoot = resolve(repoRoot, 'src/ODataApi.FunctionApp');
const command = process.argv[2] ?? 'check';
const openApi = inlinePathRefs(specPath);

if (command === 'generate') {
  writeTemplateFromOpenApi(openApi, templateRoot);
  console.log('Generated/openapi.json → Generated/operations.json → Generated/OperationFunctions.g.cs, from openapi/odata-api.yaml.');
} else if (command === 'check') {
  const errors = checkTemplateAgainstOpenApi(openApi, templateRoot);
  if (errors.length > 0) {
    console.error(errors.join('\n'));
    process.exit(1);
  }

  console.log('Function app template covers the current OpenAPI contract.');
} else {
  console.error(`Unknown command "${command}". Use "generate" or "check".`);
  process.exit(1);
}

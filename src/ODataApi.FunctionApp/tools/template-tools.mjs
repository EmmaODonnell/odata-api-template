import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const HTTP_METHODS = ['get', 'put', 'post', 'delete', 'patch', 'options', 'head', 'trace'];
const DEFAULT_NAMESPACE = 'ODataApi.FunctionApp';
const TOOL_PATH = fileURLToPath(import.meta.url);
const TEMPLATE_ROOT = resolve(dirname(TOOL_PATH), '..');
const NON_CONTRACT_FIELDS = new Set(['description', 'summary', 'externalDocs', 'example', 'examples', 'title']);

export function writeTemplateFromOpenApi(openApi, templateRoot = TEMPLATE_ROOT) {
  const snapshotPath = resolve(templateRoot, 'Generated/openapi.json');
  writeFile(snapshotPath, toJson(openApi));
  writeGeneratedFromSnapshot(templateRoot);
}

export function checkTemplateAgainstOpenApi(openApi, templateRoot = TEMPLATE_ROOT) {
  const errors = [];
  const expectedSnapshot = toJson(openApi);
  const snapshotPath = resolve(templateRoot, 'Generated/openapi.json');

  if (!existsSync(snapshotPath)) {
    errors.push('Missing Generated/openapi.json. Run npm run functions:generate.');
  } else {
    const actualSnapshot = readFileSync(snapshotPath, 'utf8');
    if (actualSnapshot !== expectedSnapshot) {
      errors.push('Generated/openapi.json is stale. Run npm run functions:generate.');
    }
  }

  return errors.concat(checkGeneratedFromSnapshot(templateRoot));
}

export function writeGeneratedFromSnapshot(templateRoot = TEMPLATE_ROOT) {
  const openApi = readSnapshot(templateRoot);
  const operations = extractOperations(openApi);
  validateOperations(operations);

  const generatedFiles = renderGeneratedFiles(operations, DEFAULT_NAMESPACE);
  for (const [relativePath, content] of Object.entries(generatedFiles)) {
    writeFile(resolve(templateRoot, relativePath), content);
  }
}

export function checkGeneratedFromSnapshot(templateRoot = TEMPLATE_ROOT) {
  const errors = [];
  let openApi;
  let operations;

  try {
    openApi = readSnapshot(templateRoot);
    operations = extractOperations(openApi);
    validateOperations(operations);
  } catch (error) {
    return [error.message];
  }

  const expectedFiles = renderGeneratedFiles(operations, DEFAULT_NAMESPACE);
  for (const [relativePath, expected] of Object.entries(expectedFiles)) {
    const target = resolve(templateRoot, relativePath);
    if (!existsSync(target)) {
      errors.push(`Missing ${relativePath}. Run node tools/template-tools.mjs generate.`);
      continue;
    }

    const actual = readFileSync(target, 'utf8');
    if (actual !== expected) {
      errors.push(`${relativePath} is stale. Run node tools/template-tools.mjs generate.`);
    }
  }

  const functionsPath = resolve(templateRoot, 'Generated/OperationFunctions.g.cs');
  if (existsSync(functionsPath)) {
    errors.push(...verifyFunctionMarkers(readFileSync(functionsPath, 'utf8'), operations));
  }

  errors.push(...checkImplementations(templateRoot, operations));

  return errors;
}

/**
 * Each contract operation is implemented in one of two ways, or not yet (dispatch answers 501):
 *  - service-config: an operation in Config/OData/column-config.json (its "ContractHash" is the reviewed contract version)
 *  - feature: a class under Features/ declaring OperationId and ContractHash
 * A changed contract fails the check until someone reviews the implementation and updates its hash.
 */
function checkImplementations(templateRoot, operations) {
  const errors = [];
  const contract = new Map(operations.map((operation) => [operation.operationId, operation]));
  const implementations = new Map();

  const add = (operationId, source, hash) => {
    if (implementations.has(operationId)) {
      errors.push(`${operationId} is implemented twice: ${implementations.get(operationId).source} and ${source}. Use either service-config or a feature.`);
      return;
    }
    implementations.set(operationId, { source, hash });
  };

  const columnConfigPath = resolve(templateRoot, 'Config/OData/column-config.json');
  if (existsSync(columnConfigPath)) {
    const columnOperations = JSON.parse(readFileSync(columnConfigPath, 'utf8'))?.ServiceConfig?.Operations ?? {};
    for (const [operationId, columns] of Object.entries(columnOperations)) {
      add(operationId, `Config/OData/column-config.json (${operationId})`, typeof columns?.ContractHash === 'string' ? columns.ContractHash : '');
    }
  }

  for (const file of listFiles(resolve(templateRoot, 'Features'), '.cs')) {
    const content = readFileSync(file, 'utf8');
    const operationIds = [...content.matchAll(/\bOperationId\b\s*=>\s*"([^"]+)"/g)].map((match) => match[1]);
    const source = relative(templateRoot, file).split(sep).join('/');
    if (operationIds.length > 1) {
      errors.push(`${source} declares more than one OperationId. Put one feature operation per file.`);
      continue;
    }
    if (operationIds.length === 1) {
      add(operationIds[0], source, readDeclaredContractHash(content));
    }
  }

  for (const [operationId, { source, hash }] of implementations) {
    const operation = contract.get(operationId);
    if (!operation) {
      errors.push(`${source} implements ${operationId}, which is not a contract operation.`);
    } else if (!hash) {
      errors.push(`${source} does not declare ContractHash for ${operationId}. Set it to ${operation.contractHash} once it matches the contract.`);
    } else if (hash !== operation.contractHash) {
      errors.push(`${source} was written for contract hash ${hash}, but ${operationId} is now ${operation.contractHash}. Review it and update ContractHash when it matches the new contract.`);
    }
  }

  return errors;
}

function listFiles(directory, extension) {
  if (!existsSync(directory)) return [];
  return readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) return listFiles(path, extension);
    return entry.name.endsWith(extension) ? [path] : [];
  });
}

export function extractOperations(openApi) {
  const paths = openApi?.paths;
  if (!paths || typeof paths !== 'object') {
    throw new Error('OpenAPI snapshot does not contain a paths object.');
  }

  const operations = [];
  for (const [path, pathItem] of Object.entries(paths)) {
    if (!pathItem || typeof pathItem !== 'object') continue;

    for (const method of HTTP_METHODS) {
      const operation = pathItem[method];
      if (!operation || typeof operation !== 'object') continue;

      const operationId = typeof operation.operationId === 'string' ? operation.operationId.trim() : '';
      const functionName = operationId ? toPascalIdentifier(operationId) : '';
      operations.push({
        method: method.toUpperCase(),
        path,
        route: path.replace(/^\//, ''),
        operationId,
        contractHash: operationId ? calculateOperationContractHash(openApi, path, method.toUpperCase(), pathItem, operation) : '',
        functionName,
        pathParameters: extractPathParameters(path),
        summary: typeof operation.summary === 'string' ? operation.summary : ''
      });
    }
  }

  return operations;
}

function validateOperations(operations) {
  const errors = [];
  const operationIds = new Map();
  const functionNames = new Map();
  const methodPaths = new Map();

  for (const operation of operations) {
    if (!operation.operationId) {
      errors.push(`${operation.method} ${operation.path} is missing operationId.`);
      continue;
    }

    addUnique(operationIds, operation.operationId, `${operation.method} ${operation.path}`, errors, 'operationId');
    addUnique(functionNames, operation.functionName, operation.operationId, errors, 'generated function name');
    addUnique(methodPaths, `${operation.method} ${operation.path}`, operation.operationId, errors, 'method/path');
  }

  if (errors.length > 0) {
    throw new Error(errors.join('\n'));
  }
}

function addUnique(map, key, value, errors, label) {
  if (!map.has(key)) {
    map.set(key, value);
    return;
  }

  errors.push(`Duplicate ${label} "${key}" found for ${map.get(key)} and ${value}.`);
}

function renderGeneratedFiles(operations, namespaceName) {
  return {
    'Generated/operations.json': toJson(operations.map(({ method, path, route, operationId, contractHash, functionName, pathParameters, summary }) => ({
      method,
      path,
      route,
      operationId,
      contractHash,
      functionName,
      pathParameters,
      summary
    }))),
    'Generated/OperationFunctions.g.cs': renderFunctions(operations, namespaceName)
  };
}

function renderFunctions(operations, namespaceName) {
  const methods = operations.map(renderFunctionMethod).join('\n\n');

  return `// <auto-generated />
// Generated/OperationFunctions.g.cs: one Azure Function per operation in Generated/operations.json.
// Written by npm run functions:generate from openapi/. Do not edit.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using ${namespaceName}.Pipeline;

namespace ${namespaceName}.Generated;

public sealed class OperationFunctions
{
    private readonly OperationPipeline _pipeline;

    public OperationFunctions(OperationPipeline pipeline)
    {
        _pipeline = pipeline;
    }

${methods}
}
`;
}

function renderFunctionMethod(operation) {
  const marker = JSON.stringify({
    operationId: operation.operationId,
    method: operation.method,
    path: operation.path,
    route: operation.route,
    functionName: operation.functionName
  });
  const routeParameters = operation.pathParameters.map((parameter) => ({
    originalName: parameter,
    parameterName: toCamelIdentifier(parameter)
  }));
  const signatureParameters = routeParameters
    .map((parameter) => `        string ${parameter.parameterName},`)
    .join('\n');
  const routeValues = renderRouteValues(routeParameters);

  return `    // route-operation: ${marker}
    [Function("${operation.operationId}")]
    public Task<HttpResponseData> ${operation.functionName}Async(
#if FUNCTION_AUTH_ANONYMOUS
        [HttpTrigger(AuthorizationLevel.Anonymous, "${operation.method.toLowerCase()}", Route = "${operation.route}")] HttpRequestData request,
#else
        [HttpTrigger(AuthorizationLevel.Function, "${operation.method.toLowerCase()}", Route = "${operation.route}")] HttpRequestData request,
#endif
${signatureParameters ? `${signatureParameters}\n` : ''}        FunctionContext context,
        CancellationToken cancellationToken)
    {
        return _pipeline.RunAsync(
            new ODataApiOperationRequest(
                "${operation.operationId}",
                "${operation.method}",
                "${operation.path}",
                request,
                context,
                ${routeValues}),
            cancellationToken);
    }`;
}

function renderRouteValues(routeParameters) {
  if (routeParameters.length === 0) {
    return 'new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)';
  }

  const entries = routeParameters
    .map((parameter) => `                    ["${parameter.originalName}"] = ${parameter.parameterName}`)
    .join(',\n');

  return `new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
${entries}
                }`;
}

function readDeclaredContractHash(handlerContent) {
  return handlerContent.match(/\bContractHash\b\s*=>\s*"([^"]+)"/)?.[1] ?? '';
}

function calculateOperationContractHash(openApi, path, method, pathItem, operation) {
  const contract = {
    method,
    path,
    parameters: pathItem.parameters ?? [],
    operationId: operation.operationId,
    security: operation.security ?? openApi.security ?? [],
    requestBody: operation.requestBody ?? null,
    responses: operation.responses ?? {}
  };

  const dereferenced = dereferenceLocalRefs(openApi, contract);
  const normalized = stripNonContractFields(dereferenced);
  return `sha256:${createHash('sha256').update(stableStringify(normalized)).digest('hex')}`;
}

function dereferenceLocalRefs(root, node, seenRefs = new Set()) {
  if (Array.isArray(node)) {
    return node.map((item) => dereferenceLocalRefs(root, item, seenRefs));
  }

  if (!node || typeof node !== 'object') {
    return node;
  }

  if (typeof node.$ref === 'string' && node.$ref.startsWith('#/')) {
    const ref = node.$ref;
    if (seenRefs.has(ref)) {
      return { $ref: ref };
    }

    const nextSeenRefs = new Set(seenRefs);
    nextSeenRefs.add(ref);
    const resolved = readJsonPointer(root, ref);
    const siblingEntries = Object.entries(node).filter(([key]) => key !== '$ref');
    return {
      $ref: ref,
      resolved: dereferenceLocalRefs(root, resolved, nextSeenRefs),
      ...Object.fromEntries(siblingEntries.map(([key, value]) => [key, dereferenceLocalRefs(root, value, seenRefs)]))
    };
  }

  return Object.fromEntries(
    Object.entries(node).map(([key, value]) => [key, dereferenceLocalRefs(root, value, seenRefs)])
  );
}

function readJsonPointer(root, pointer) {
  return pointer
    .slice(2)
    .split('/')
    .reduce((current, segment) => {
      const key = segment.replace(/~1/g, '/').replace(/~0/g, '~');
      if (!current || typeof current !== 'object' || !(key in current)) {
        throw new Error(`Unable to resolve local OpenAPI reference ${pointer}.`);
      }

      return current[key];
    }, root);
}

function stripNonContractFields(node) {
  if (Array.isArray(node)) {
    return node.map(stripNonContractFields);
  }

  if (!node || typeof node !== 'object') {
    return node;
  }

  return Object.fromEntries(
    Object.entries(node)
      .filter(([key]) => !NON_CONTRACT_FIELDS.has(key))
      .map(([key, value]) => [key, stripNonContractFields(value)])
  );
}

function stableStringify(value) {
  return JSON.stringify(sortObjectKeys(value));
}

function sortObjectKeys(value) {
  if (Array.isArray(value)) {
    return value.map(sortObjectKeys);
  }

  if (!value || typeof value !== 'object') {
    return value;
  }

  return Object.fromEntries(
    Object.keys(value)
      .sort()
      .map((key) => [key, sortObjectKeys(value[key])])
  );
}

function verifyFunctionMarkers(functionsContent, operations) {
  const markerPrefix = '// route-operation: ';
  const markers = functionsContent
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter((line) => line.startsWith(markerPrefix))
    .map((line) => JSON.parse(line.slice(markerPrefix.length)));

  const errors = [];
  if (markers.length !== operations.length) {
    errors.push(`Generated Function count ${markers.length} does not match OpenAPI operation count ${operations.length}.`);
  }

  const markersByKey = new Map(markers.map((marker) => [`${marker.method} ${marker.path}`, marker]));
  for (const operation of operations) {
    const key = `${operation.method} ${operation.path}`;
    const marker = markersByKey.get(key);
    if (!marker) {
      errors.push(`Generated Functions are missing ${key} (${operation.operationId}).`);
      continue;
    }

    if (marker.operationId !== operation.operationId || marker.route !== operation.route) {
      errors.push(`Generated Function marker for ${key} does not match the OpenAPI operation.`);
    }
  }

  return errors;
}

function readSnapshot(templateRoot) {
  const snapshotPath = resolve(templateRoot, 'Generated/openapi.json');
  if (!existsSync(snapshotPath)) {
    throw new Error('Missing Generated/openapi.json.');
  }

  return JSON.parse(readFileSync(snapshotPath, 'utf8'));
}

function extractPathParameters(path) {
  return Array.from(path.matchAll(/\{([^}]+)\}/g), (match) => match[1]);
}

function toPascalIdentifier(value) {
  const normalized = value
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .split(/[^A-Za-z0-9]+/)
    .filter(Boolean)
    .map((part) => `${part.charAt(0).toUpperCase()}${part.slice(1)}`)
    .join('');

  return safeIdentifier(normalized || 'Operation');
}

function toCamelIdentifier(value) {
  const pascal = toPascalIdentifier(value);
  const camel = `${pascal.charAt(0).toLowerCase()}${pascal.slice(1)}`;
  return safeIdentifier(camel);
}

function safeIdentifier(value) {
  const identifier = value.replace(/[^A-Za-z0-9_]/g, '_');
  const safe = /^[A-Za-z_]/.test(identifier) ? identifier : `value${identifier}`;
  return CSHARP_KEYWORDS.has(safe) ? `route${safe.charAt(0).toUpperCase()}${safe.slice(1)}` : safe;
}

function toJson(value) {
  return `${JSON.stringify(value, null, 2)}\n`;
}

function writeFile(path, content) {
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, content);
}

const CSHARP_KEYWORDS = new Set([
  'abstract', 'as', 'base', 'bool', 'break', 'byte', 'case', 'catch', 'char',
  'checked', 'class', 'const', 'continue', 'decimal', 'default', 'delegate',
  'do', 'double', 'else', 'enum', 'event', 'explicit', 'extern', 'false',
  'finally', 'fixed', 'float', 'for', 'foreach', 'goto', 'if', 'implicit',
  'in', 'int', 'interface', 'internal', 'is', 'lock', 'long', 'namespace',
  'new', 'null', 'object', 'operator', 'out', 'override', 'params', 'private',
  'protected', 'public', 'readonly', 'record', 'ref', 'return', 'sbyte',
  'sealed', 'short', 'sizeof', 'stackalloc', 'static', 'string', 'struct',
  'switch', 'this', 'throw', 'true', 'try', 'typeof', 'uint', 'ulong',
  'unchecked', 'unsafe', 'ushort', 'using', 'virtual', 'void', 'volatile',
  'while'
]);

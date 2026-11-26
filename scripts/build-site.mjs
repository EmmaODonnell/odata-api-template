import { cpSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';

const siteDir = 'site';
const scalarConfig = JSON.parse(readFileSync('scalar.config.json', 'utf8'));
const routeConfig = scalarConfig.navigation.routes['/'];
const referenceConfig = routeConfig.config ?? {};
const effectiveReferenceConfig = { ...referenceConfig };
const serverUrl = process.env.SCALAR_API_SERVER_URL?.trim();
if (serverUrl) {
  effectiveReferenceConfig.servers = [
    {
      url: serverUrl,
      description: process.env.SCALAR_API_SERVER_DESCRIPTION?.trim() || 'Configured API server',
    },
  ];
}

const proxyUrl = process.env.SCALAR_PROXY_URL?.trim();
if (proxyUrl) {
  effectiveReferenceConfig.proxyUrl = proxyUrl;
}

// The same bundle the app reads (npm run functions:generate; functions:check keeps it current).
const spec = JSON.parse(readFileSync(resolve('src/ODataApi.FunctionApp/Generated/openapi.json'), 'utf8'));
const serializedConfig = JSON.stringify({
  content: spec,
  theme: scalarConfig.siteConfig?.theme ?? 'default',
  ...effectiveReferenceConfig,
}).replaceAll('</script', '<\\/script');

rmSync(siteDir, { recursive: true, force: true });
mkdirSync(siteDir, { recursive: true });

const assetsDir = scalarConfig.assetsDir?.trim();
if (assetsDir && existsSync(assetsDir)) {
  for (const assetName of readdirSync(assetsDir)) {
    cpSync(join(assetsDir, assetName), join(siteDir, assetName), { recursive: true });
  }
}

writeFileSync(
  join(siteDir, 'index.html'),
  `<!doctype html>
<html lang="en">
  <head>
    <title>OData API Template</title>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1" />
    <style>
      body {
        margin: 0;
      }
    </style>
  </head>
  <body>
    <div id="app"></div>
    <script>
      (async () => {
        const scalarConfig = ${serializedConfig};

        const loadScalar = () =>
          new Promise((resolve, reject) => {
            const script = document.createElement('script');
            script.src = 'https://cdn.jsdelivr.net/npm/@scalar/api-reference@1.60.0';
            script.onload = resolve;
            script.onerror = reject;
            document.body.appendChild(script);
          });

        try {
          await loadScalar();
          Scalar.createApiReference('#app', scalarConfig);
        } catch (error) {
          console.error(error);
        }
      })();
    </script>
  </body>
</html>
`,
);

writeFileSync(
  join(siteDir, 'staticwebapp.config.json'),
  `${JSON.stringify(
    {
      navigationFallback: {
        rewrite: '/index.html',
      },
      globalHeaders: {
        'X-Content-Type-Options': 'nosniff',
        'Referrer-Policy': 'strict-origin-when-cross-origin',
      },
    },
    null,
    2,
  )}\n`,
);

console.log('Built Scalar API reference at site/index.html');

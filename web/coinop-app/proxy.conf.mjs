// Same-origin calls to /api are forwarded to the API. Aspire injects its address via WithReference(api).
const target =
  process.env.services__api__https__0 ??
  process.env.services__api__http__0 ??
  'https://localhost:7311';

const route = { target, secure: false, changeOrigin: true };

export default {
  '/api': route,
  '/openapi': route,
  '/health': route,
};

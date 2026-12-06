# Local Development & Production Deployment Guide

## 1. Local Development (Zero-Docker SQLite Mode)

### Prerequisites
- .NET SDK 8+ (verified on .NET 10 SDK)
- Node.js 20+ & npm

### Backend
```powershell
cd backend
dotnet restore
dotnet run --project src/ReferFlow.Api --urls http://localhost:5080
```
- `appsettings.Development.json` (git-ignored) uses local SQLite (`referflow.db`) for zero-dependency local startup.
- Register a new user via `/register` in the UI to begin onboarding.
- OpenAPI JSON: `http://localhost:5080/openapi/v1.json`
- Swagger UI: `http://localhost:5080/swagger`

### Frontend
```powershell
cd frontend
npm install
npm run dev
```
- Vite runs on `http://localhost:5173` and proxies `/api` and `/hubs` to `http://localhost:5080`.

### Running Tests
```powershell
cd backend
dotnet test
```

## 2. Production Architecture: Vercel (Frontend) + AWS EC2 (Backend with $200 Credits)

Nothing is hardcoded in source files — all secrets and endpoints are injected at build/runtime via environment variables.

### Backend on AWS EC2 (Ubuntu + Docker Compose + Caddy HTTPS)
1. Provision a `t3.small` Ubuntu EC2 instance (open inbound TCP ports `22`, `80`, `443`) and point DNS A record `api.yourdomain.com` to its Elastic IP.
2. Copy `.env.example` to `.env` and fill in your secrets without committing `.env`:
   - `POSTGRES_PASSWORD`, `JWT_SECRET_KEY` (32+ chars)
   - `CORS_ALLOWED_ORIGINS=https://<your-vercel-domain>`
   - `GMAIL_CLIENT_ID`, `GMAIL_CLIENT_SECRET`, `GMAIL_REDIRECT_URI=https://<your-vercel-domain>/settings?gmail_callback=1`
   - `AI_PROVIDER=OpenAI`, `AI_BASE_URL=https://bedrock-mantle.us-east-1.api.aws/v1`, `AI_MODEL=openai.gpt-oss-120b`, `AI_API_KEY=<active-key>`
   - `API_DOMAIN=api.yourdomain.com`
3. Start the production stack (PostgreSQL + .NET 10 API + Caddy HTTPS + persistent DataProtection keys & resume storage):
```bash
docker compose -f deploy/aws/docker-compose.aws.yml --env-file .env up -d --build
```
4. Verify health: `curl https://api.yourdomain.com/health`

### Frontend on Vercel
1. Set `VITE_API_URL=https://api.yourdomain.com` in Vercel Project Settings -> Environment Variables (Production & Preview).
2. Deploy `frontend/` (uses `frontend/vercel.json` for SPA routing and `npm run build`).
3. Update Google Cloud Console Authorized Redirect URIs to include `https://<your-vercel-domain>/settings?gmail_callback=1`.

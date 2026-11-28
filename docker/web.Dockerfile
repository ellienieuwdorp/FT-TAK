# FT-TAK web client — Vite build served by nginx. Build context is the repo root.

# ---------- build ----------
FROM node:22-alpine AS build
WORKDIR /src

COPY frontend/package*.json ./
RUN if [ -f package-lock.json ]; then npm ci; else npm install; fi

COPY frontend/ ./
RUN npm run build

# ---------- runtime ----------
FROM nginx:1.27-alpine
COPY --from=build /src/dist /usr/share/nginx/html
COPY docker/nginx.conf /etc/nginx/conf.d/default.conf
EXPOSE 80

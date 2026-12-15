# widget-dev (infra/docker-compose.yml, profile frontend): Vite dev server with the dev host page on 5173.
FROM node:24-alpine AS dev
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --ignore-scripts
COPY . .
EXPOSE 5173
CMD ["npx", "vite", "--host", "0.0.0.0", "--port", "5173"]

# Production assets (widget.js + widget-app.js + lazy chunks), copied by whatever serves /widget/v1/.
FROM node:24-alpine AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --ignore-scripts
COPY . .
RUN npm run size

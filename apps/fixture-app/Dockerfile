# Fixture app: Node runs the TypeScript sources directly (type stripping), no build step, no runtime deps.
FROM node:krypton-alpine3.24
WORKDIR /app
COPY package.json ./
COPY src ./src
ENV NODE_ENV=production PORT=4000
USER node
EXPOSE 4000
CMD ["node", "src/main.ts"]

# Admin console: production Angular build served by unprivileged nginx on port 80 inside the container (compose maps
# 4200:80). /v1 is proxied to the Gateway so the browser calls the API same-origin.
FROM node:krypton-alpine3.24 AS build
WORKDIR /app
COPY package.json package-lock.json .npmrc ./
RUN npm ci --no-audit --no-fund
COPY angular.json tsconfig.json tsconfig.app.json ./
COPY public ./public
COPY src ./src
RUN npx ng build --configuration production

FROM nginxinc/nginx-unprivileged:1.31.7-alpine3.24
COPY nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /app/dist/admin-console/browser /usr/share/nginx/html
EXPOSE 8080

# OpenJibo TV helper (fork): converts one live channel and plays it on Jibo's face.
# Built by docker compose (service "tv"). See docs/home-features.md, "Jibo TV".
FROM node:22-alpine
RUN apk add --no-cache ffmpeg openssh-client
WORKDIR /app
RUN npm init -y >/dev/null && npm install --omit=dev hls.js@0.14.17 >/dev/null
COPY server.js /app/
EXPOSE 8091 8092
CMD ["node", "/app/server.js"]

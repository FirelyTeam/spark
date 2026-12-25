
FROM mongo:8.3.18@sha256:34be06c7f5c32c92e765027e9a06b6dd7765906e724a809e3e988155695bf236

ENV ARCHIVE=/home/stu3.archive.gz

COPY .docker/linux/stu3.archive.gz /home/
COPY .docker/linux/mongorestore.sh /docker-entrypoint-initdb.d/

RUN chmod +x /docker-entrypoint-initdb.d/mongorestore.sh

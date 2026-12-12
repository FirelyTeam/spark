
FROM mongo:8.3.17@sha256:a387ca714af4a646dc05ae2006998315875726f93be45fe83be5f7076b636afa

ENV ARCHIVE=/home/stu3.archive.gz

COPY .docker/linux/stu3.archive.gz /home/
COPY .docker/linux/mongorestore.sh /docker-entrypoint-initdb.d/

RUN chmod +x /docker-entrypoint-initdb.d/mongorestore.sh

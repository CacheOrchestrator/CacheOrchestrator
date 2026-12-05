FROM debian:trixie-slim
RUN apt-get update && apt-get install -y --no-install-recommends apache2 libapache2-mod-auth-openidc ca-certificates && rm -rf /var/lib/apt/lists/* && a2enmod ssl proxy_http auth_openidc headers && a2dissite 000-default && printf 'Listen 8443\n' > /etc/apache2/ports.conf
COPY console.conf /etc/apache2/sites-enabled/console.conf
EXPOSE 8443
CMD ["apache2ctl", "-D", "FOREGROUND"]

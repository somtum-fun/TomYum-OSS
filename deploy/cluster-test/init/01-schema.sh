#!/bin/sh
# The osu-web tables TomYum reads (the tests' schema), TomYum's own database, and BanchoBot.
set -e
mysql -uroot -p"$MYSQL_ROOT_PASSWORD" -e "CREATE DATABASE osu; CREATE DATABASE tomyum;"
mysql -uroot -p"$MYSQL_ROOT_PASSWORD" osu < /schema/osu-web-schema.sql
mysql -uroot -p"$MYSQL_ROOT_PASSWORD" osu -e "INSERT INTO phpbb_users (user_id, username, username_clean, user_password, user_email, user_sig, user_occ, user_interests, country_acronym) VALUES (3, 'BanchoBot', 'banchobot', '', 'bot@cluster.test', '', '', '', 'XX');"


/*!40101 SET @OLD_CHARACTER_SET_CLIENT=@@CHARACTER_SET_CLIENT */;
/*!40101 SET @OLD_CHARACTER_SET_RESULTS=@@CHARACTER_SET_RESULTS */;
/*!40101 SET @OLD_COLLATION_CONNECTION=@@COLLATION_CONNECTION */;
/*!50503 SET NAMES utf8mb4 */;
/*!40103 SET @OLD_TIME_ZONE=@@TIME_ZONE */;
/*!40103 SET TIME_ZONE='+00:00' */;
/*!40014 SET @OLD_UNIQUE_CHECKS=@@UNIQUE_CHECKS, UNIQUE_CHECKS=0 */;
/*!40014 SET @OLD_FOREIGN_KEY_CHECKS=@@FOREIGN_KEY_CHECKS, FOREIGN_KEY_CHECKS=0 */;
/*!40101 SET @OLD_SQL_MODE=@@SQL_MODE, SQL_MODE='NO_AUTO_VALUE_ON_ZERO' */;
/*!40111 SET @OLD_SQL_NOTES=@@SQL_NOTES, SQL_NOTES=0 */;
DROP TABLE IF EXISTS `migrations`;
/*!40101 SET @saved_cs_client     = @@character_set_client */;
/*!50503 SET character_set_client = utf8mb4 */;
CREATE TABLE `migrations` (
  `name` varchar(256) NOT NULL,
  `migrated` tinyint(1) NOT NULL DEFAULT '0',
  PRIMARY KEY (`name`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
/*!40101 SET character_set_client = @saved_cs_client */;

LOCK TABLES `migrations` WRITE;
/*!40000 ALTER TABLE `migrations` DISABLE KEYS */;
INSERT INTO `migrations` VALUES ('mysql.1.sql',1),('mysql.2.sql',1),('mysql.3.sql',1),('mysql.4.sql',1),('mysql.5.sql',1),('mysql.6.sql',1),('mysql.7.sql',1);
/*!40000 ALTER TABLE `migrations` ENABLE KEYS */;
UNLOCK TABLES;
DROP TABLE IF EXISTS `settings`;
/*!40101 SET @saved_cs_client     = @@character_set_client */;
/*!50503 SET character_set_client = utf8mb4 */;
CREATE TABLE `settings` (
  `key` varchar(32) NOT NULL,
  `value` text,
  PRIMARY KEY (`key`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
/*!40101 SET character_set_client = @saved_cs_client */;

LOCK TABLES `settings` WRITE;
/*!40000 ALTER TABLE `settings` DISABLE KEYS */;
/*!40000 ALTER TABLE `settings` ENABLE KEYS */;
UNLOCK TABLES;
DROP TABLE IF EXISTS `tags`;
/*!40101 SET @saved_cs_client     = @@character_set_client */;
/*!50503 SET character_set_client = utf8mb4 */;
CREATE TABLE `tags` (
  `id` int NOT NULL AUTO_INCREMENT,
  `name` varchar(32) NOT NULL,
  `timestamp` timestamp NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (`id`),
  KEY `name` (`name`)
) ENGINE=InnoDB AUTO_INCREMENT=4 DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
/*!40101 SET character_set_client = @saved_cs_client */;

LOCK TABLES `tags` WRITE;
/*!40000 ALTER TABLE `tags` DISABLE KEYS */;
INSERT INTO `tags` VALUES (1,'holiday','2026-12-03 21:06:06'),(2,'beach','2026-12-03 21:06:06'),(3,'menus','2026-12-03 21:06:06');
/*!40000 ALTER TABLE `tags` ENABLE KEYS */;
UNLOCK TABLES;
DROP TABLE IF EXISTS `uploads`;
/*!40101 SET @saved_cs_client     = @@character_set_client */;
/*!50503 SET character_set_client = utf8mb4 */;
CREATE TABLE `uploads` (
  `id` int NOT NULL AUTO_INCREMENT,
  `user_id` int DEFAULT NULL,
  `code` varchar(64) NOT NULL,
  `filename` varchar(128) NOT NULL,
  `storage_path` varchar(256) NOT NULL,
  `published` tinyint(1) NOT NULL DEFAULT '1',
  `timestamp` timestamp NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (`id`),
  KEY `code` (`code`),
  KEY `user_id` (`user_id`),
  CONSTRAINT `uploads_ibfk_1` FOREIGN KEY (`user_id`) REFERENCES `users` (`id`) ON DELETE SET NULL ON UPDATE CASCADE
) ENGINE=InnoDB AUTO_INCREMENT=9 DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
/*!40101 SET character_set_client = @saved_cs_client */;

LOCK TABLES `uploads` WRITE;
/*!40000 ALTER TABLE `uploads` DISABLE KEYS */;
INSERT INTO `uploads` VALUES (1,1,'holiday-sunset','sunset.png','FixE4/hunIFIgE25.png',1,'2026-12-03 21:06:05'),(2,1,'ZujOlaxu94','notes.txt','FixE4/ZujOlaxu94.txt',1,'2026-12-03 21:06:05'),(3,1,'custom.code','backup.tar.gz','FixE4/custom.code.gz',1,'2026-12-03 21:06:05'),(4,1,'LAgaWifA44','private.png','FixE4/LAgaWifA44.png',0,'2026-12-03 21:06:05'),(5,1,'SEvEfUNO77','README','FixE4/SEvEfUNO77.',1,'2026-12-03 21:06:05'),(6,2,'hUVIkoHA62','alice.png','ZIqA5/hUVIkoHA62.png',0,'2026-12-03 21:06:05'),(7,3,'duXIKOYo85','bob.txt','QIsU8/duXIKOYo85.txt',1,'2026-12-03 21:06:06'),(8,1,'QAhUvOvu70','Café menu.txt','FixE4/QAhUvOvu70.txt',1,'2026-12-03 21:06:06');
/*!40000 ALTER TABLE `uploads` ENABLE KEYS */;
UNLOCK TABLES;
DROP TABLE IF EXISTS `uploads_tags`;
/*!40101 SET @saved_cs_client     = @@character_set_client */;
/*!50503 SET character_set_client = utf8mb4 */;
CREATE TABLE `uploads_tags` (
  `upload_id` int NOT NULL,
  `tag_id` int NOT NULL,
  PRIMARY KEY (`upload_id`,`tag_id`),
  KEY `tag_id` (`tag_id`),
  CONSTRAINT `uploads_tags_ibfk_1` FOREIGN KEY (`upload_id`) REFERENCES `uploads` (`id`) ON DELETE CASCADE ON UPDATE CASCADE,
  CONSTRAINT `uploads_tags_ibfk_2` FOREIGN KEY (`tag_id`) REFERENCES `tags` (`id`) ON DELETE CASCADE ON UPDATE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
/*!40101 SET character_set_client = @saved_cs_client */;

LOCK TABLES `uploads_tags` WRITE;
/*!40000 ALTER TABLE `uploads_tags` DISABLE KEYS */;
INSERT INTO `uploads_tags` VALUES (1,1),(6,1),(1,2),(8,3);
/*!40000 ALTER TABLE `uploads_tags` ENABLE KEYS */;
UNLOCK TABLES;
DROP TABLE IF EXISTS `users`;
/*!40101 SET @saved_cs_client     = @@character_set_client */;
/*!50503 SET character_set_client = utf8mb4 */;
CREATE TABLE `users` (
  `id` int NOT NULL AUTO_INCREMENT,
  `email` varchar(30) NOT NULL,
  `username` varchar(30) NOT NULL,
  `password` varchar(256) NOT NULL,
  `user_code` varchar(5) DEFAULT NULL,
  `token` varchar(256) DEFAULT NULL,
  `active` tinyint(1) NOT NULL DEFAULT '1',
  `is_admin` tinyint(1) NOT NULL DEFAULT '0',
  `registration_date` timestamp NOT NULL DEFAULT CURRENT_TIMESTAMP,
  `remember_selector` varchar(16) DEFAULT NULL,
  `remember_token` varchar(256) DEFAULT NULL,
  `remember_expire` timestamp NULL DEFAULT NULL,
  `activate_token` varchar(32) DEFAULT NULL,
  `reset_token` varchar(32) DEFAULT NULL,
  `current_disk_quota` bigint NOT NULL DEFAULT '0',
  `max_disk_quota` bigint NOT NULL DEFAULT '-1',
  `ldap` tinyint(1) NOT NULL DEFAULT '0',
  `hide_uploads` tinyint(1) NOT NULL DEFAULT '0',
  `copy_raw` tinyint(1) NOT NULL DEFAULT '0',
  PRIMARY KEY (`id`),
  UNIQUE KEY `email` (`email`),
  KEY `username` (`username`,`user_code`,`token`),
  KEY `remember_selector` (`remember_selector`),
  KEY `activate_token` (`activate_token`),
  KEY `reset_token` (`reset_token`)
) ENGINE=InnoDB AUTO_INCREMENT=4 DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
/*!40101 SET character_set_client = @saved_cs_client */;

LOCK TABLES `users` WRITE;
/*!40000 ALTER TABLE `users` DISABLE KEYS */;
INSERT INTO `users` VALUES (1,'admin@example.com','admin','$2y$10$.N0IdjeCYaeVe7DJI.NIH.g9ZXok0rduKHpQD7M9zR5lHYCJSSmVO','FixE4','token_df55893242056bc053b26e88927980a3',1,1,'2026-12-03 21:06:02',NULL,NULL,NULL,NULL,NULL,254,-1,0,0,0),(2,'alice@example.com','alice','$2y$10$ok4C.84d8CyA0EJlw69Tp.jHy5INpoePoOxU9ugJEb2pouo1bcOwa','ZIqA5','token_70cc2137476cbec1b7551e485250a544',1,0,'2026-12-03 21:06:05',NULL,NULL,NULL,'',NULL,74,-1,0,1,0),(3,'bob@example.com','bob','$2y$10$O88M2oFZWzw5ZtU9hjsk.OQDh42JbnL90fcqCLA.pX6QA6SpnoVh.','QIsU8','token_5eef273810d37631a790d4244add565e',1,0,'2026-12-03 21:06:05',NULL,NULL,NULL,'',NULL,13,-1,0,0,0);
/*!40000 ALTER TABLE `users` ENABLE KEYS */;
UNLOCK TABLES;
/*!40103 SET TIME_ZONE=@OLD_TIME_ZONE */;

/*!40101 SET SQL_MODE=@OLD_SQL_MODE */;
/*!40014 SET FOREIGN_KEY_CHECKS=@OLD_FOREIGN_KEY_CHECKS */;
/*!40014 SET UNIQUE_CHECKS=@OLD_UNIQUE_CHECKS */;
/*!40101 SET CHARACTER_SET_CLIENT=@OLD_CHARACTER_SET_CLIENT */;
/*!40101 SET CHARACTER_SET_RESULTS=@OLD_CHARACTER_SET_RESULTS */;
/*!40101 SET COLLATION_CONNECTION=@OLD_COLLATION_CONNECTION */;
/*!40111 SET SQL_NOTES=@OLD_SQL_NOTES */;


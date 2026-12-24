import java.sql.Timestamp;
import java.time.LocalDate;
import java.time.LocalDateTime;
import java.time.LocalTime;
import java.time.OffsetDateTime;
import java.time.format.DateTimeFormatter;
import java.time.format.DateTimeFormatterBuilder;
import java.time.format.ResolverStyle;
import java.time.temporal.ChronoField;
import java.time.temporal.TemporalAccessor;
import java.util.Date;
import java.util.Locale;

/**
 * The forms of a date parameter other than an ISO 8601 date and time. The .NET server reads them
 * too, such as 2024-03-05, 2024-03-05 14:15:16, 3/5/2024 2:15:16 PM, March 5, 2024 and 14:15.
 */
final class DateForms {

    private static final DateTimeFormatter FORMS = new DateTimeFormatterBuilder()
            .parseCaseInsensitive()
            .appendPattern("[EEEE, ][EEE, ]"
                    + "[uuuu-M-d][uuuu/M/d][M/d/uuuu][MMMM d, uuuu][MMM d, uuuu][d MMMM uuuu][d MMM uuuu]"
                    + "['T'][ ][h:mm[:ss] a][H:mm[:ss]]")
            .appendFraction(ChronoField.NANO_OF_SECOND, 0, 9, true)
            .appendPattern("[ ][XXX][XX][X][O]")
            .toFormatter(Locale.ENGLISH)
            .withResolverStyle(ResolverStyle.STRICT);

    private DateForms() {
    }

    /** Throws DateTimeParseException when the text is in none of the forms. */
    static Date parse(String s) {
        TemporalAccessor t = FORMS.parseBest(s,
                OffsetDateTime::from, LocalDateTime::from, LocalDate::from, LocalTime::from);
        if (t instanceof OffsetDateTime) {
            return Date.from(((OffsetDateTime) t).toInstant());
        }
        if (t instanceof LocalDate) {
            return serverTime(((LocalDate) t).atStartOfDay());
        }
        if (t instanceof LocalTime) {
            return serverTime(LocalDate.now().atTime((LocalTime) t));
        }
        return serverTime((LocalDateTime) t);
    }

    /** The default for a date parameter with no value, as on the .NET server. */
    static Date today() {
        return serverTime(LocalDate.now().atStartOfDay());
    }

    /** The engine prints a Date in the server's time zone, so this prints as the date and time given. */
    static Date serverTime(LocalDateTime t) {
        return new Date(Timestamp.valueOf(t).getTime());
    }
}

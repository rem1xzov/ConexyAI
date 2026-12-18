import { useTranslation } from 'react-i18next';
import type { OperatorProfile } from '../../types/api';
import { EmailLink } from './EmailLink';
import { LegalLayout } from './LegalLayout';
import { REGISTRATION_TERMS_VERSION } from './registrationTermsVersion';

interface RegistrationTermsProps {
  operator: OperatorProfile;
  onBack: () => void;
}

export function RegistrationTerms({ operator, onBack }: RegistrationTermsProps) {
  const { i18n } = useTranslation();
  const isRussian = i18n.language.startsWith('ru');

  return (
    <LegalLayout
      title={isRussian ? 'Условия регистрации: 18+' : 'Registration terms: 18+'}
      updatedAt={REGISTRATION_TERMS_VERSION}
      onBack={onBack}
    >
      <p>
        Создание учётной записи в CONEXYAI допускается только для лиц, достигших 18 лет.
        Это условие применяется при регистрации для бесплатного и платного доступа к Сервису.
        Если вам не исполнилось 18 лет, не создавайте учётную запись.
      </p>
      <p>
        При регистрации пользователь отдельно заявляет «Подтверждаю, что мне исполнилось 18 лет»,
        самостоятельно проставляя отметку в форме. Пользователь обязуется не предоставлять
        заведомо неверные сведения о своём возрасте. Сервис фиксирует факт подтверждения,
        его дату и время и редакцию настоящего условия.
      </p>
      <p>
        Отметка фиксирует заявление пользователя, а не проверку возраста по документам. Если
        Исполнителю станет известно, что заявленное требование не соблюдено, он вправе ограничить
        доступ к учётной записи с соблюдением применимого законодательства и прав пользователя.
        Настоящие условия не исключают и не ограничивают ответственность Исполнителя,
        установленную законом.
      </p>
      <p>
        Вопросы о регистрации можно направить Исполнителю ({operator.name}) на{' '}
        <EmailLink email={operator.email} />. См. также{' '}
        <a href="#/privacy">Политику обработки персональных данных</a> и{' '}
        <a href="#/offer">Публичную оферту о платном доступе</a>.
      </p>
    </LegalLayout>
  );
}
